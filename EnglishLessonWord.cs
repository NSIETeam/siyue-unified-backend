using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Siyue;

public partial class WordDocuments
{
    public static byte[] EnglishLesson(string unit, EnglishTeachingTools.Lesson lesson)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            var body = new Body();
            void Line(string text, bool heading = false, bool newPage = false)
            {
                foreach (var line in text.Replace("\r", "").Split('\n')) {
                    var paragraph = new Paragraph();
                    if (newPage) {
                        paragraph.Append(new ParagraphProperties(new PageBreakBefore()));
                        newPage = false;
                    }
                    var run = new Run(new RunProperties(new RunFonts { EastAsia = "Microsoft YaHei", Ascii = "Calibri" },
                        new FontSize { Val = heading ? "30" : "22" }));
                    if (heading) run.RunProperties!.Append(new Bold());
                    run.Append(new Text(line) { Space = SpaceProcessingModeValues.Preserve });
                    paragraph.Append(run);
                    body.Append(paragraph);
                }
            }
            void Exercises(string level, EnglishTeachingTools.Exercise[] questions, bool answers)
            {
                Line(level, heading: true);
                for (var i = 0; i < questions.Length; i++) {
                    var q = questions[i];
                    Line(answers ? $"{i + 1}. {q.Answer}\n解析：{q.Explanation}" : $"{i + 1}. {q.Question}");
                }
            }
            Line(unit, heading: true);
            Line("七年级英语 · 学生讲义");
            Line(lesson.Handout);
            Exercises("基础练习", lesson.Basic, answers: false);
            Exercises("提升练习", lesson.Advanced, answers: false);
            Line("教师参考 · 板书与答案", heading: true, newPage: true);
            Line("板书", heading: true);
            Line(lesson.Board);
            Exercises("基础练习答案", lesson.Basic, answers: true);
            Exercises("提升练习答案", lesson.Advanced, answers: true);
            main.Document = new Document(body);
            main.Document.Save();
        }
        return stream.ToArray();
    }
}
