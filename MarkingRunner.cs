using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace Siyue;

/// <summary>Runs the folder-scoped diagnostics worker without publishing its result.</summary>
public sealed class MarkingRunner(IConfiguration config)
{
    private const int MaxStdoutBytes = 8 * 1024 * 1024;
    private const int MaxStderrBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<JsonElement> RunAsync(string folder, object model, string? fingerprint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var script = config["Diagnostics:Runner"];
        if (string.IsNullOrWhiteSpace(script) || !Path.IsPathFullyQualified(script))
            throw new InvalidOperationException("Diagnostics:Runner 必须是脚本的绝对路径。");
        var python = config["Diagnostics:Python"];
        if (string.IsNullOrWhiteSpace(python)) python = "python3";
        var timeoutText = config["Diagnostics:TimeoutSeconds"];
        int timeoutSeconds = 900;
        if (timeoutText != null && (!int.TryParse(timeoutText, out timeoutSeconds) || timeoutSeconds < 1 || timeoutSeconds > 7200))
            throw new InvalidOperationException("Diagnostics:TimeoutSeconds 必须在 1 到 7200 之间。");

        byte[] input;
        try { input = JsonSerializer.SerializeToUtf8Bytes(new { folder, config = model, fingerprint }, JsonOptions); }
        catch (Exception)
        { throw new InvalidOperationException("判题请求无法序列化。"); }

        var info = new ProcessStartInfo(python) {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        info.ArgumentList.Add(script);
        using var process = new Process { StartInfo = info };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var limit = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token, limit.Token);
        try {
            try {
                if (!process.Start()) throw new InvalidOperationException();
            } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) {
                throw new InvalidOperationException("无法启动判题进程，请检查 Python 和脚本配置。");
            }
            var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, MaxStdoutBytes, limit, linked.Token);
            var stderr = ReadBoundedAsync(process.StandardError.BaseStream, MaxStderrBytes, limit, linked.Token);
            var write = WriteInputAsync(process, input, linked.Token);
            await process.WaitForExitAsync(linked.Token);
            await write;
            var output = await stdout;
            await stderr;
            JsonElement root;
            try {
                using var document = JsonDocument.Parse(output);
                root = document.RootElement.Clone();
            } catch (JsonException) {
                throw new InvalidOperationException("判题进程返回了无效 JSON。");
            }
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("判题进程返回的数据格式不正确。");
            if (status.GetString() != "done") {
                var code = root.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
                throw new InvalidOperationException(code == 409 ? "判题任务冲突，请检查输入或稍后重试。" : "判题任务未完成，请检查输入后重试。");
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException("判题进程异常退出。");
            if (!root.TryGetProperty("fingerprint", out var fp) || fp.ValueKind != JsonValueKind.String
                || !IsFingerprint(fp.GetString()) || !root.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("判题进程返回的数据格式不正确。");
            return root;
        } catch (OperationCanceledException) {
            if (ct.IsCancellationRequested) throw new OperationCanceledException("判题任务已取消。", ct);
            if (limit.IsCancellationRequested) throw new InvalidOperationException("判题进程输出超过允许大小。");
            throw new TimeoutException("判题任务超时。");
        } catch (IOException) {
            throw new InvalidOperationException("判题进程通信失败。");
        } finally {
            try {
                if (!process.HasExited) {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or TimeoutException) { }
        }
    }

    private static bool IsFingerprint(string? value)
    {
        if (value is not { Length: 64 }) return false;
        foreach (var ch in value) if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return false;
        return true;
    }

    private static async Task WriteInputAsync(Process process, byte[] input, CancellationToken ct)
    {
        try {
            await process.StandardInput.BaseStream.WriteAsync(input, ct);
            await process.StandardInput.BaseStream.FlushAsync(ct);
        } catch (IOException) { /* The child may reject the request before reading all of it. */ }
        finally { process.StandardInput.Close(); }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationTokenSource limit, CancellationToken ct)
    {
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        while (true) {
            int count = await stream.ReadAsync(buffer, ct);
            if (count == 0) return result.ToArray();
            if (result.Length + count > maximum) {
                limit.Cancel();
                throw new OperationCanceledException(ct);
            }
            result.Write(buffer, 0, count);
        }
    }
}
