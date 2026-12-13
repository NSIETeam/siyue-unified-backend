using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

public sealed record SimilarBankRow(string Key, string Topic, string TopicName, string Subject, string Stage,
    string Grade, string Difficulty, string QType, string Stem);
public sealed record SimilarPracticeItem(Guid OriginalId, Guid HandoutId, string OriginalLabel, string BankKey,
    string Topic, string Stem);
public sealed record SimilarPracticeSnapshot(SimilarPracticeItem[] Items, int Missing);

public sealed partial class SimilarQuestionBank
{
    sealed record Candidate(SimilarBankRow Row, string Fingerprint, HashSet<string> Tokens);
    sealed record Index(ILookup<string, Candidate> ByFingerprint, ILookup<string, Candidate> ByEquationShape,
        ILookup<string, Candidate> ByTopic);

    readonly SemaphoreSlim refresh = new(1);
    Index? index;
    DateTimeOffset expires;

    async Task<Index> Load(Data db, CancellationToken ct)
    {
        await refresh.WaitAsync(ct);
        try {
            if (expires > DateTimeOffset.UtcNow && index is not null) return index;
            var rows = await db.Database.SqlQueryRaw<SimilarBankRow>("""
                SELECT q.key AS "Key", q.topic_key AS "Topic", t.name AS "TopicName",
                       q.subject AS "Subject", q.stage AS "Stage", q.grade AS "Grade",
                       q.difficulty AS "Difficulty", q.qtype AS "QType", q.stem AS "Stem"
                FROM bank.question AS q JOIN bank.topic AS t ON t.key = q.topic_key
                WHERE q.kind = 'knowledge' AND q.lang = 'zh'
                  AND q.answer <> '' AND q.solution <> '' AND q.options = '[]'::jsonb
                  AND length(q.stem) BETWEEN 8 AND 450
                ORDER BY q.key
                """).ToArrayAsync(ct);
            index = Build(rows);
            expires = DateTimeOffset.UtcNow.AddMinutes(10);
            return index;
        } finally { refresh.Release(); }
    }

    internal async Task<Dictionary<Guid, SimilarPracticeItem[]>> Recommend(
        Data db, IEnumerable<QuestionSnapshot> originals, CancellationToken ct)
    {
        var sources = originals.DistinctBy(q => q.Id).ToArray();
        Guard.That(db.Database.IsNpgsql(), "当前环境尚未连接共享题库", 503);
        return Match(await Load(db, ct), sources);
    }

    internal static Dictionary<Guid, SimilarPracticeItem[]> Match(
        SimilarBankRow[] rows, QuestionSnapshot[] originals) => Match(Build(rows), originals);

    static Index Build(SimilarBankRow[] rows)
    {
        var items = rows.Where(row => SafeStem(row.Stem) && row.QType != "choice")
            .Select(row => new Candidate(row, Fingerprint(row.Stem), Tokens(row.Stem)))
            .Where(item => item.Fingerprint.Length >= 8).ToArray();
        return new(items.ToLookup(x => x.Fingerprint),
            items.Where(x => SolvedLinearEquation(x.Row.Stem) != null).ToLookup(x => SolvedLinearEquation(x.Row.Stem)!),
            items.ToLookup(x => x.Row.Topic));
    }

    static Dictionary<Guid, SimilarPracticeItem[]> Match(Index index, QuestionSnapshot[] originals)
    {
        var sourceText = originals.ToDictionary(q => q.Id, SourceStem);
        var used = sourceText.Values.Where(x => x.Length > 0).Select(Fingerprint).ToHashSet();
        return originals.ToDictionary(q => q.Id, q => {
            var raw = sourceText[q.Id];
            var stem = Fingerprint(raw);
            if (stem.Length < 8) return [];
            var tokens = Tokens(raw);
            var direct = index.ByFingerprint[stem].ToArray();
            var equationShape = SolvedLinearEquation(raw);
            if (direct.Length == 0 && equationShape != null)
                direct = index.ByEquationShape[equationShape].ToArray();
            // A topic name in an OCR fragment can describe a distractor, a
            // diagram or the chapter rather than the operation being practiced.
            var topics = direct.Select(x => x.Row.Topic).Distinct().ToArray();
            var exact = topics.Length != 1 ? Array.Empty<SimilarPracticeItem>() : FromBank(index, q, direct[0],
                stem, tokens, used, equationShape);
            return exact;
        });
    }

    static SimilarPracticeItem[] FromBank(Index index, QuestionSnapshot q, Candidate basis, string stem,
        HashSet<string> tokens, HashSet<string> used, string? equationShape) => index.ByTopic[basis.Row.Topic]
        .Where(x => !used.Contains(x.Fingerprint) && !SamePrompt(x.Fingerprint, stem) &&
            x.Row.Subject == basis.Row.Subject && x.Row.Stage == basis.Row.Stage && x.Row.Grade == basis.Row.Grade &&
            Math.Abs(Level(x.Row.Difficulty) - Level(basis.Row.Difficulty)) <= 1 &&
            (equationShape == null || SolvedLinearEquation(x.Row.Stem) != null))
        .Select(x => (Item: x, Score: Similarity(tokens, x.Tokens)))
        .Where(x => x.Score >= .22)
        .OrderBy(x => Math.Abs(Level(x.Item.Row.Difficulty) - Level(basis.Row.Difficulty)))
        .ThenByDescending(x => x.Score).ThenBy(x => x.Item.Row.Key, StringComparer.Ordinal)
        .DistinctBy(x => x.Item.Fingerprint).Take(8)
        .Select(x => new SimilarPracticeItem(q.Id, q.HandoutId, q.Label, x.Item.Row.Key,
            x.Item.Row.TopicName, x.Item.Row.Stem.Trim())).ToArray();

    internal static async Task<ILookup<Guid, SimilarPracticeItem>> ReviewedForPrint(Data db, Guid classId,
        Guid courseId, Guid[] studentIds, IEnumerable<Question> questions, CancellationToken ct)
    {
        var originals = questions.ToDictionary(q => q.Id);
        var artifacts = await db.LearningArtifacts.AsNoTracking()
            .Where(a => a.ClassId == classId && a.CourseId == courseId && studentIds.Contains(a.StudentId) &&
                a.Kind == "variants" && a.State == "approved" && a.RequestKey.StartsWith("wrong-print:"))
            .OrderByDescending(a => a.CreatedAt).Select(a => new { a.Id, a.StudentId, a.PayloadJson }).ToArrayAsync(ct);
        var approved = artifacts.SelectMany(a => {
            var payload = Json.Read<VariantPayload>(a.PayloadJson);
            return payload.SourceRevisions == null ? [] : payload.Items
                .Where(item => originals.TryGetValue(item.SourceQuestionId, out var q) && q.Confirmed &&
                    q.Revision == payload.SourceRevisions.GetValueOrDefault(q.Id, -1) &&
                    ValidPrintVariant(item.Question, q.BlocksJson))
                .Select(item => {
                    var q = originals[item.SourceQuestionId];
                    return (a.StudentId, Item: new SimilarPracticeItem(q.Id, q.HandoutId, q.Label,
                        "reviewed-variant:" + a.Id, item.KnowledgePoint, item.Question.Trim()));
                });
        });
        var current = await ClassSimilarDrafts.Current(db, classId, courseId, originals.Values, ct);
        var shared = current.Where(entry => entry.Value.State == "approved").SelectMany(entry => {
            var draft = entry.Value;
            var q = originals[entry.Key];
            return Json.Read<VariantPayload>(draft.PayloadJson).Items.Where(i => i.SourceQuestionId == q.Id &&
                q.Confirmed && ValidPrintVariant(i.Question, q.BlocksJson)).Select(i => new SimilarPracticeItem(
                q.Id, q.HandoutId, q.Label, "class-reviewed-variant:" + draft.Id, i.KnowledgePoint, i.Question.Trim()));
        }).ToArray();
        return approved.Concat(studentIds.SelectMany(studentId => shared.Select(item => (StudentId: studentId, Item: item))))
            .ToLookup(x => x.StudentId, x => x.Item);
    }

    internal static SimilarPracticeSnapshot Select(IEnumerable<Guid> ids,
        Dictionary<Guid, SimilarPracticeItem[]> candidates, IEnumerable<SimilarPracticeItem>? reviewed = null,
        IEnumerable<Question>? originalQuestions = null)
    {
        var approved = reviewed?.ToLookup(x => x.OriginalId);
        var selected = new List<SimilarPracticeItem>();
        var excluded = (originalQuestions ?? []).Select(q => Fingerprint(SourceStem(q.BlocksJson)))
            .Where(stem => stem.Length > 0).ToArray();
        var used = new HashSet<string>(excluded);
        var missing = 0;
        foreach (var id in ids) {
            var item = (candidates.GetValueOrDefault(id) ?? []).FirstOrDefault(x => used.Add(Fingerprint(x.Stem))) ??
                approved?[id].FirstOrDefault(x => {
                    var stem = Fingerprint(x.Stem);
                    return !excluded.Any(original => SamePrompt(stem, original)) && used.Add(stem);
                });
            if (item is null) missing++;
            else selected.Add(item);
        }
        return new(selected.ToArray(), missing);
    }

    static string SourceStem(QuestionSnapshot original)
    {
        return SourceStem(original.BlocksJson);
    }

    static string SourceStem(string blocksJson)
    {
        return SourceStem(Json.Read<ContentBlock[]>(blocksJson));
    }

    static string SourceStem(ContentBlock[] blocks)
    {
        var lines = blocks.SelectMany(b => b.Text.Split('\n')).Select(line => line.Trim()).Where(line => line.Length > 0);
        var stem = string.Join(' ', lines.TakeWhile(line => !AnswerLinePattern().IsMatch(line)));
        return stem.Length <= 1000 ? stem : "";
    }

    internal static string StemWithoutLabel(ContentBlock[] blocks) =>
        LeadLabel().Replace(SourceStem(blocks).Normalize(NormalizationForm.FormKC).Replace('−', '-'), "");

    static bool SafeStem(string text) => !UnsafeStemPattern().IsMatch(text);

    internal static bool ValidPrintVariant(string question, string originalBlocks)
    {
        if (question.Trim().Length is < 8 or > 2000 || !SafeStem(question)) return false;
        var originalText = SourceStem(originalBlocks);
        var original = Fingerprint(originalText);
        var candidate = Fingerprint(question);
        if (candidate.Length < 8 || SamePrompt(candidate, original)) return false;
        var originalNumbers = NumericData(originalText);
        var candidateNumbers = NumericData(question);
        return originalNumbers.Length == 0 || candidateNumbers.Length > 0 &&
            !originalNumbers.SequenceEqual(candidateNumbers);
    }

    static string? SolvedLinearEquation(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC).Replace('−', '-');
        var match = LinearEquation().Match(LeadLabel().Replace(normalized, ""));
        return match.Success ? Shape(string.Concat(match.Groups[1].Value.Where(c => !char.IsWhiteSpace(c)))) : null;
    }

    [GeneratedRegex(@"^\s*解方程\s*:?\s*((?=[^，。;；]+x)[0-9x+*/=() -]+?=[0-9x+*/() -]+)(?=\s*(?:[，。.;；]|$))")]
    private static partial Regex LinearEquation();

    static string[] NumericData(string text)
    {
        var content = LeadLabel().Replace(text.Trim().Normalize(NormalizationForm.FormKC), "");
        return Numbers().Matches(content).Select(x => x.Value).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    static string Fingerprint(string text)
    {
        var value = LeadLabel().Replace(text.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace('−', '-'), "");
        return string.Concat(value.Where(c => char.IsLetterOrDigit(c) || "+-*/×÷=><≤≥∠√⊥∥.%^".Contains(c)));
    }

    static string Shape(string text) => Numbers().Replace(text, "#");

    static bool SamePrompt(string left, string right) => left == right ||
        (EquationSignature(left) is string equation && equation == EquationSignature(right)) ||
        (Math.Min(left.Length, right.Length) >= 14 && Math.Min(left.Length, right.Length) >= .86 * Math.Max(left.Length, right.Length)
            && (left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal)));

    static string? EquationSignature(string text)
    {
        var matches = EquationPattern().Matches(text);
        return matches.Count == 1 && matches[0].Length >= 6 ? matches[0].Value : null;
    }

    [GeneratedRegex(@"[a-z0-9+*/^().-]+=[a-z0-9+*/^().-]+")]
    private static partial Regex EquationPattern();

    static HashSet<string> Tokens(string raw)
    {
        var text = Shape(Fingerprint(raw));
        return Enumerable.Range(0, Math.Max(0, text.Length - 1))
            .Select(i => text.Substring(i, 2)).Where(s => s.Any(char.IsLetter)).ToHashSet();
    }

    static double Similarity(HashSet<string> left, HashSet<string> right) =>
        left.Count(right.Contains) / (double)Math.Max(1, Math.Min(left.Count, right.Count));

    static int Level(string difficulty) => difficulty switch {
        "basic" or "1" => 1, "standard" or "2" => 2, "advanced" or "3" => 3, _ => 4
    };

    [GeneratedRegex(@"^(?:[【\[]\s*(?:例题?|练习?|测|题|第)?\s*[0-9一二三四五六七八九十]+(?:\s*[-–—]\s*[0-9]+)*\s*题?\s*[】\]]|(?:例题?|练习?|测|题)\s*[0-9一二三四五六七八九十]+\s+|(?:[【\[]\s*)?(?:(?:例题?|练习?|测|题|第)\s*)?[0-9一二三四五六七八九十]+\s*(?:题|[】\].、:]))\s*")]
    private static partial Regex LeadLabel();

    [GeneratedRegex(@"^[\s【\[]*(?:参考答案|答案|解答|解析|解法|证明过程)\s*[:：】\]]")]
    private static partial Regex AnswerLinePattern();

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"如图|见图|右图|下图|上图|如下图|选项|下列.+(?:正确|错误)|参考答案|答案\s*[:：]|解析\s*[:：]|https?://|<[^>]+>|[\ufffd$\\]")]
    private static partial Regex UnsafeStemPattern();
}

public partial class WordDocuments
{
    async Task<(string Docx, string Pdf)> SimilarPracticePdf(ExportDocument export, string dir, CancellationToken ct)
    {
        var snapshot = Json.Read<SimilarPracticeSnapshot>(export.SnapshotJson);
        Guard.That(snapshot.Items.Length > 0, "没有可生成的相似题");
        var metadata = await BookletMetadata(export, snapshot.Items
            .Select(item => new QuestionSnapshot(item.OriginalId, item.HandoutId, item.OriginalLabel, "", "[]", false)).ToArray(), ct);
        metadata[0] = export.StudentName.Trim() + "相似题练习";
        var path = Path.Combine(dir, "similar-practice.docx");
        using (var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document)) {
            var main = doc.AddMainDocumentPart();
            var body = new System.Xml.Linq.XElement(W + "body", ClassroomHeading(metadata));
            for (var i = 0; i < snapshot.Items.Length; i++) {
                var item = snapshot.Items[i];
                var lines = item.Stem.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                body.Add(P($"{i + 1}. {lines[0]}", line: 360, after: 100));
                foreach (var line in lines.Skip(1)) body.Add(P(line, line: 360, after: 100));
                for (var line = 0; line < 3; line++) body.Add(Spacer(AnswerLine));
            }
            body.Add(BookletSection(11906));
            Write(main, new System.Xml.Linq.XElement(W + "document", new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "w", W), body));
        }
        return (path, await Convert(path, "pdf", dir, ct));
    }
}
