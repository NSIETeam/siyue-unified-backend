using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Siyue;

public sealed record CanonicalEvidence(string ContentHash, string MathHash, string ContextHash, string[] ImageHashes);

/// <summary>Exact, conservative content identity. No fuzzy text, OCR, or image similarity.</summary>
public static class LibraryCanonicalizer
{
    const string RuleVersion = "siyue-canonical-xml-v1";
    static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    static readonly XNamespace WP = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    static readonly XNamespace PIC = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    static readonly XNamespace W14 = "http://schemas.microsoft.com/office/word/2010/wordml";
    static readonly XNamespace WP14 = "http://schemas.microsoft.com/office/word/2010/wordprocessingDrawing";
    static readonly Regex ShaPattern = new("^[0-9a-fA-F]{64}$");
    static readonly Regex Prefix = new(@"^\s*(?<label>[【\[]?\s*(?:例(?:题)?|练(?:习|习题)?|测(?:试题|试)?|习题|题)\s*[0-9０-９一二三四五六七八九十百]+(?:\s*[-－﹣—]\s*[0-9０-９]+)*\s*[】\]]?\s*[.．、:：]?|第\s*[0-9０-９一二三四五六七八九十百]+\s*题[.．、:：]?|[【\[]\s*[0-9０-９]{1,3}\s*[】\]]|[0-9０-９]{1,3}\s*[.．、](?![0-9０-９]))\s*");

    public static CanonicalEvidence Compute(CanonicalPayload payload, string contextDocxPath,
        IReadOnlyDictionary<string, byte[]> assetBytes, string displayLabel = "")
    {
        Require(payload.SchemaVersion == 1, "Unsupported canonical schema version");
        Require(payload.Blocks is { Length: > 0 and <= 2000 } && payload.Assets != null, "Canonical blocks or assets missing");
        Require(ShaPattern.IsMatch(payload.ContextDocxSha256 ?? ""), "Context hash missing");
        using (var stream = File.OpenRead(contextDocxPath))
            Require(H(SHA256.HashData(stream)) == payload.ContextDocxSha256.ToLowerInvariant(), "Immutable context DOCX hash mismatch");
        using var contextZip = ZipFile.OpenRead(contextDocxPath);
        var verifiedAssets = new HashSet<string>(StringComparer.Ordinal);
        var blocks = payload.Blocks.Select(Parse).ToArray();
        Require(blocks.All(x => x.Name == W + "p" || x.Name == W + "tbl"), "Only complete paragraph or table blocks are canonical questions");
        Require(!blocks.Any(x => x.DescendantsAndSelf(W + "sectPr").Any()), "A question cannot contain section boundaries");
        var referencedImages = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks) {
            foreach (var attr in block.DescendantsAndSelf().Attributes().Where(x => x.Name.Namespace == R).ToArray()) {
                Require(attr.Name.LocalName == "embed" && (attr.Parent!.Name == A + "blip" || attr.Parent.Name.LocalName == "svgBlip") ||
                    attr.Name.LocalName == "id" && attr.Parent!.Name == V + "imagedata", "Unsupported non-image relationship in canonical XML");
                var rid = attr.Value;
                Require(payload.Assets.TryGetValue(rid, out var asset) && assetBytes.TryGetValue(rid, out _), "Canonical asset bytes missing");
                Require(ShaPattern.IsMatch(asset!.Sha256 ?? "") && !string.IsNullOrWhiteSpace(asset.ContentType) && asset.ContentType.StartsWith("image/", StringComparison.Ordinal), "Invalid image metadata");
                var hash = Hash(assetBytes[rid]);
                Require(hash.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase), "Canonical asset hash mismatch");
                if (verifiedAssets.Add(rid)) VerifyContextAsset(contextZip, rid, hash, asset.ContentType);
                referencedImages.Add(hash);
                attr.Value = "sha256:" + hash + ";" + asset.ContentType.ToLowerInvariant();
            }
            foreach (var attr in block.DescendantsAndSelf().Attributes().Where(IsEditMetadata).ToArray()) attr.Remove();
            foreach (var properties in block.Descendants(WP + "docPr")) {
                properties.Attribute("id")?.Remove();
                if (((string?)properties.Attribute("name"))?.StartsWith("SiyuePDF", StringComparison.Ordinal) == true) properties.SetAttributeValue("name", "SiyuePDF");
                if (((string?)properties.Attribute("title"))?.StartsWith("siyue-pdf:", StringComparison.Ordinal) == true) properties.Attribute("title")!.Remove();
            }
            foreach (var properties in block.Descendants(PIC + "cNvPr")) properties.Attribute("id")?.Remove();
        }
        // An explicit occurrence label is mandatory before removing a numeric prefix.
        // Never remove numeric values or inline references elsewhere in the stem.
        RemoveOccurrenceLabel(blocks[0], displayLabel);
        Require(referencedImages.Count > 0 || blocks.Any(b => b.Descendants().Any(t => t.Name.LocalName == "t" && !string.IsNullOrWhiteSpace(t.Value))), "Empty question after occurrence label removal");
        var contextHash = ContextHash(contextDocxPath);
        var math = blocks.SelectMany(x => x.DescendantsAndSelf()).Where(x => x.Name.Namespace == M && !x.Ancestors().Any(a => a.Name.Namespace == M)).ToArray();
        var mathHash = Hash(Encode(math));
        using var canonical = new MemoryStream();
        using (var writer = new BinaryWriter(canonical, Encoding.UTF8, true)) {
            writer.Write(RuleVersion); writer.Write(contextHash); writer.Write(payload.SchemaVersion);
            writer.Write(Encode(blocks));
        }
        return new(Hash(canonical.ToArray()), mathHash, contextHash, referencedImages.ToArray());
    }

    static void VerifyContextAsset(ZipArchive zip, string rid, string hash, string contentType)
    {
        XElement PartXml(string path) {
            var entry = zip.GetEntry(path) ?? throw new InvalidDataException("Canonical context part missing");
            using var input = entry.Open(); using var reader = new StreamReader(input, Encoding.UTF8, true); return Parse(reader.ReadToEnd());
        }
        var rel = PartXml("word/_rels/document.xml.rels").Elements().SingleOrDefault(x => (string?)x.Attribute("Id") == rid);
        Require(rel != null && ((string?)rel.Attribute("Type"))?.EndsWith("/image", StringComparison.Ordinal) == true && (string?)rel.Attribute("TargetMode") != "External", "Asset has no matching embedded image in context");
        var target = (string?)rel!.Attribute("Target") ?? "";
        Require(!target.Contains('\\') && !target.StartsWith("//", StringComparison.Ordinal) && (target.StartsWith('/') || !Uri.TryCreate(target, UriKind.Absolute, out _)), "Invalid context image target");
        var uri = new Uri(new Uri("https://package.invalid/word/document.xml"), target);
        Require(uri.Host == "package.invalid" && uri.Query.Length == 0 && uri.Fragment.Length == 0, "Invalid context image target");
        var part = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        var image = zip.GetEntry(part) ?? throw new InvalidDataException("Canonical context image missing");
        using (var input = image.Open()) Require(H(SHA256.HashData(input)) == hash, "Asset differs from immutable context image");
        var types = PartXml("[Content_Types].xml");
        var actualType = (string?)types.Elements().FirstOrDefault(x => x.Name.LocalName == "Override" && (string?)x.Attribute("PartName") == "/" + part)?.Attribute("ContentType") ??
            (string?)types.Elements().FirstOrDefault(x => x.Name.LocalName == "Default" && (string?)x.Attribute("Extension") == Path.GetExtension(part).TrimStart('.'))?.Attribute("ContentType");
        Require(string.Equals(actualType, contentType, StringComparison.OrdinalIgnoreCase), "Asset content type differs from immutable context");
    }

    static string ContextHash(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        Require(zip.Entries.Count <= 5000 && zip.Entries.Sum(x => x.Length) <= 209_715_200, "Context DOCX exceeds package limits");
        Require(zip.Entries.Select(x => x.FullName).Distinct(StringComparer.Ordinal).Count() == zip.Entries.Count, "Duplicate DOCX package entries");
        var parts = zip.Entries.Where(x => x.FullName is "word/styles.xml" or "word/numbering.xml" or "word/fontTable.xml" or "word/_rels/fontTable.xml.rels" ||
            x.FullName.StartsWith("word/theme/", StringComparison.Ordinal) || x.FullName.StartsWith("word/fonts/", StringComparison.Ordinal)).OrderBy(x => x.FullName, StringComparer.Ordinal);
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, true)) {
            writer.Write("siyue-canonical-context-v1");
            foreach (var part in parts) {
                using var input = part.Open(); using var content = new MemoryStream(); input.CopyTo(content);
                var bytes = content.ToArray();
                writer.Write(part.FullName);
                if (part.FullName.EndsWith(".xml", StringComparison.Ordinal) || part.FullName.EndsWith(".rels", StringComparison.Ordinal)) {
                    var xml = Parse(Encoding.UTF8.GetString(bytes));
                    foreach (var attribute in xml.DescendantsAndSelf().Attributes().Where(IsEditMetadata).ToArray()) attribute.Remove();
                    writer.Write(Hash(Encode([xml])));
                } else writer.Write(Hash(bytes));
            }
            var settings = zip.GetEntry("word/settings.xml");
            if (settings != null) {
                using var input = settings.Open(); using var content = new MemoryStream(); input.CopyTo(content);
                var xml = Parse(Encoding.UTF8.GetString(content.ToArray()));
                var relevant = xml.Elements().Where(x => x.Name == M + "mathPr" || x.Name.Namespace == W && x.Name.LocalName is "compat" or "defaultTabStop" or "decimalSymbol" or "listSeparator" or "themeFontLang" or "clrSchemeMapping" or "characterSpacingControl" or "doNotUseMarginsForDrawingGridOrigin" or "drawingGridHorizontalSpacing" or "drawingGridVerticalSpacing").ToArray();
                if (relevant.Length > 0) { writer.Write("word/settings.xml:rendering-properties"); writer.Write(Hash(Encode(relevant))); }
            }
        }
        return Hash(data.ToArray());
    }

    static void RemoveOccurrenceLabel(XElement block, string displayLabel)
    {
        if (block.Name != W + "p" || string.IsNullOrWhiteSpace(displayLabel)) return;
        var texts = block.Descendants(W + "t").ToArray();
        var match = Prefix.Match(string.Concat(texts.Select(x => x.Value)));
        if (!match.Success || LabelKey(match.Groups["label"].Value) != LabelKey(displayLabel)) return;
        var remaining = match.Length;
        foreach (var text in texts) { var take = Math.Min(remaining, text.Value.Length); text.Value = text.Value[take..]; remaining -= take; if (remaining == 0) break; }
    }
    static string LabelKey(string label) => Regex.Replace(label.Normalize(NormalizationForm.FormKC), @"[\s【】\[\].．、:：]", "");
    static bool IsEditMetadata(XAttribute attribute) => attribute.Name.Namespace == W && attribute.Name.LocalName.StartsWith("rsid", StringComparison.Ordinal) ||
        attribute.Name.Namespace == W14 && attribute.Name.LocalName is "paraId" or "textId" ||
        attribute.Name.Namespace == WP14 && attribute.Name.LocalName is "anchorId" or "editId";
    static XElement Parse(string xml) {
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 209_715_200 });
        return XElement.Load(reader);
    }
    static byte[] Encode(IEnumerable<XElement> elements) {
        using var data = new MemoryStream(); using (var writer = new BinaryWriter(data, Encoding.UTF8, true)) foreach (var element in elements) Write(writer, element);
        return data.ToArray();
    }
    static void Write(BinaryWriter writer, XElement element) {
        writer.Write((byte)1); writer.Write(element.Name.ToString());
        foreach (var attribute in element.Attributes().Where(x => !x.IsNamespaceDeclaration).OrderBy(x => x.Name.ToString(), StringComparer.Ordinal)) { writer.Write((byte)2); writer.Write(attribute.Name.ToString()); writer.Write(attribute.Value); }
        foreach (var node in element.Nodes()) switch (node) {
            case XElement child: Write(writer, child); break;
            case XText text: writer.Write((byte)3); writer.Write(text.Value); break;
            case XComment: break;
            default: writer.Write((byte)4); writer.Write(node.ToString()); break;
        }
        writer.Write((byte)0);
    }
    static string H(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();
    static string Hash(byte[] bytes) => H(SHA256.HashData(bytes));
    static void Require(bool value, string message) { if (!value) throw new InvalidDataException("Canonical question rejected: " + message); }
}
