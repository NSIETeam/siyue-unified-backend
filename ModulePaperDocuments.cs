using DocumentFormat.OpenXml.Packaging;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace Siyue;

public partial class WordDocuments
{
    async Task<(string Docx, string Pdf)> ModulePaperPdf(MaterialPaperSnapshot snapshot, ModulePaperLayout layout, string dir, CancellationToken ct)
    {
        var template = layout.Template;
        ResearchTemplates.Validate(template);
        var width = template.Paper == "B5" ? 10318 : 11906;
        var height = template.Paper == "B5" ? 14570 : 16838;
        var margin = (int)Math.Round(template.MarginMm * 56.693);
        var line = template.FontSize * 30;
        var fontSize = (template.FontSize * 2).ToString();
        Guard.That(snapshot.Questions.Length == layout.Sections.Sum(s => s.QuestionCount), "讲义题位与模块不一致", 422);
        var contexts = new Dictionary<string, string>();
        foreach (var payload in snapshot.Questions.Concat(layout.Sections.SelectMany(s => s.Notes).Select(n => n.Content))) {
            if (contexts.ContainsKey(payload.SourceKey)) continue;
            var path = await Materialize(payload.SourceKey, dir, "module-context-" + contexts.Count + ".docx", ct);
            CheckPackage(path);
            await using var bytes = File.OpenRead(path);
            var actual = System.Convert.ToHexStringLower(await SHA256.HashDataAsync(bytes, ct));
            Guard.That(actual == payload.SourceHash, "讲义原稿校验失败，请重新选择模块", 409);
            contexts.Add(payload.SourceKey, path);
        }

        var output = Path.Combine(dir, "module-handout.docx");
        using (var doc = WordprocessingDocument.Create(output, DocumentFormat.OpenXml.WordprocessingDocumentType.Document)) {
            var main = doc.AddMainDocumentPart();
            var body = new XElement(W + "body");
            var section = ResearchPageSection(main, template, width, height, margin);
            if (template.Cover) {
                body.Add(Spacer(1800), P(snapshot.Title, "44", align: "center", line: 700),
                    P(layout.Purpose, "26", align: "center", line: 600), P("学生讲义", "24", align: "center"), Break());
            }
            body.Add(P(snapshot.Title, "32", align: "center", line: 520, after: 180),
                P(layout.Purpose + "  ·  姓名：____________    日期：____________", "20", align: "center", after: 220));
            var questionIndex = 0;
            var partIndex = 0;
            void AddContent(MaterialPaperQuestion item, string? label, bool keepSourceStyle) {
                ct.ThrowIfCancellationRequested();
                using var source = WordprocessingDocument.Open(contexts[item.SourceKey], false);
                var blocks = Json.Read<ContentBlock[]>(item.BlocksJson);
                Guard.That(blocks.Length > 0, "讲义模块中含有缺少原稿的内容", 422);
                var content = ComposeBlocks(main, source.MainDocumentPart!, blocks, "module" + ++partIndex + "_", label,
                    line: line, maxImageWidth: (width - margin * 2) * 635L, restorePdfScale: true, preserveFormatting: keepSourceStyle);
                if (!keepSourceStyle) foreach (var size in content.SelectMany(p => p.Descendants(W + "rPr")).Elements(W + "sz"))
                    size.SetAttributeValue(W + "val", fontSize);
                if (label != null && content.All(p => p.Name != W + "p")) body.Add(P(label, fontSize, line: line));
                body.Add(content);
            }
            foreach (var module in layout.Sections) {
                var heading = P(module.Title, "26", border: true, line: 480, after: 100);
                heading.Element(W + "pPr")!.Add(new XElement(W + "keepNext"));
                var origin = P(module.Book + " · " + module.Lecture, "18", line: 260, after: 120);
                origin.Element(W + "pPr")!.Add(new XElement(W + "keepNext"));
                body.Add(heading, origin);
                var notes = module.Notes.ToLookup(n => n.BeforeQuestionIndex);
                for (var slot = 0; slot <= module.QuestionCount; slot++) {
                    foreach (var note in notes[slot]) AddContent(note.Content, null, true);
                    if (slot == module.QuestionCount) break;
                    var label = layout.QuestionTemplate switch {
                        "example" => $"例{questionIndex+1}：", "exercise" => $"{questionIndex+1}.", _ => null
                    };
                    AddContent(snapshot.Questions[questionIndex++], label, layout.QuestionTemplate == "source");
                    // Paragraph spacing supplies writing room without orphaning a page of empty lines.
                    var last = body.Elements().Last();
                    if (last.Name != W + "p") { last = Spacer(); body.Add(last); }
                    var properties = last.Element(W + "pPr");
                    if (properties == null) { properties = new XElement(W + "pPr"); last.AddFirst(properties); }
                    var spacing = properties.Element(W + "spacing");
                    if (spacing == null) { spacing = new XElement(W + "spacing"); properties.Add(spacing); }
                    spacing.SetAttributeValue(W + "after", template.AnswerLines * line + 160);
                }
            }
            body.Add(section);
            Write(main, new XElement(W + "document", new XAttribute(XNamespace.Xmlns + "w", W),
                new XAttribute(XNamespace.Xmlns + "r", R), body));
        }
        return (output, await Convert(output, "pdf", dir, ct));
    }
}
