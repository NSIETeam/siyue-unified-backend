using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace Siyue;

// Id identifies a position in this copy. Origin identifies immutable source content.
public record PrepRef(string Source, string Version, string Part);
public record PrepRow(string Id, PrepRef Origin, bool Question, string Text, string Answer, string Analysis,
    string[] Knowledge, bool HasPreview, Guid? ResearchItemId = null);
public record PrepModule(string Id, PrepRef Origin, string Title, string Topic, PrepRow[] Rows);
public record PrepDocument(string Source, string Version, PrepModule[] Modules);
public record PrepChange(Guid Id, string Target, string Kind, PrepRef[] Picks);
public record PrepEdit(string SourceVersion, int Revision, PrepChange[] Changes);

public sealed class PrepDocuments(string source, string version, string subject)
{
    readonly List<PrepModule> modules = [];
    readonly List<PrepRow> rows = [];
    readonly List<ContentBlock> blocks = [];
    readonly Dictionary<string,ContentBlock[]> previews = [];
    string title = "", topic = "";
    bool question;
    int rowNumber;
    static readonly Regex TopicHeading = new(@"^\s*[【\[]?\s*(?:知识点|知识模块|考点)\s*(?:[一二三四五六七八九十百\d]+)?(?:\s*[】\]：:、.．\-]\s*|\s+)+(.{1,80}?)\s*$", RegexOptions.NonBacktracking);
    static readonly Regex Generic = new(@"^(?:学习目标|知识梳理|例题讲解|随堂练习|巩固练习|课堂练习|配套练习|例题|练习|课后作业|基础巩固|能力提升|拓展探究|本讲目标|方法总结|典型例题|分层练习|训练目标|知识导图)$");

    public static string HeadingTopic(string text) => TopicHeading.Match(text) is { Success:true } match
        ? match.Groups[1].Value.Trim(' ','】',']') : "";

    void AddRow(bool isQuestion, string text, string answer, string analysis, string[] knowledge, ContentBlock[] content, Guid? item = null)
    {
        var id = "q" + ++rowNumber;
        // Word rendering preserves equations, tables, cropping and inline drawings together.
        var complex = content.Any(b => b.Kind=="table" || XElement.Parse(b.Xml).DescendantsAndSelf()
            .Any(e=>e.Name.LocalName is "oMath" or "oMathPara" or "drawing" or "pict" or "object" or "txbxContent"));
        if (complex) previews[id] = content;
        rows.Add(new(id,new(source,version,id),isQuestion,isQuestion ? WordDocuments.WithoutQuestionLabel(text) : text,
            answer,analysis,LibraryClassification.Knowledge(subject,text,knowledge.Concat(topic.Length > 0 ? [topic] : Array.Empty<string>())),complex,item));
    }
    void FlushRow()
    {
        if (blocks.Count > 0) AddRow(question,string.Join("\n",blocks.Select(b=>b.Text)),"","",[],blocks.ToArray());
        blocks.Clear();
        question = false;
    }
    void Section(string heading, string knowledge)
    {
        FlushRow();
        if (rows.Count > 0 || title.Length > 0) {
            var id = "m" + (modules.Count + 1);
            modules.Add(new(id,new(source,version,id),title,topic,rows.ToArray()));
            rows.Clear();
        }
        title = heading;
        topic = knowledge;
    }
    void ReadBlock(ContentBlock block, bool firstQuestion = false)
    {
        var xml = XElement.Parse(block.Xml);
        var text = block.Text.Trim();
        var style = (string?)xml.Element(WordDocuments.W+"pPr")?.Element(WordDocuments.W+"pStyle")?.Attribute(WordDocuments.W+"val") ?? "";
        if (Generic.IsMatch(text)) { FlushRow(); blocks.Add(block); FlushRow(); return; }
        var explicitTopic = HeadingTopic(text);
        if (explicitTopic.Length > 0 || (style.StartsWith("Heading",StringComparison.OrdinalIgnoreCase) ||
            style is "SiyuePdfHeading" or "SiyuePdfContext" || style.StartsWith("标题")) && text.Length is > 0 and <= 80) {
            Section(text, explicitTopic.Length > 0 ? explicitTopic : Generic.IsMatch(text) ? "" : text);
            return;
        }
        var drawing = xml.Descendants().FirstOrDefault(x=>x.Name.LocalName=="docPr");
        if (firstQuestion || WordDocuments.IsQuestionStart(text) || (string?)drawing?.Attribute("descr")=="question" ||
            xml.Element(WordDocuments.W+"pPr")?.Element(WordDocuments.W+"numPr") is XElement num &&
            num.Element(WordDocuments.W+"ilvl")?.Attribute(WordDocuments.W+"val")?.Value is null or "0") {
            FlushRow(); question = true;
        }
        if (text.Length>0 || xml.Descendants().Any(x=>x.Name.LocalName is "drawing" or "pict" or "oMath" or "object" or "tbl"))
            blocks.Add(block);
    }
    public (PrepDocument Document, Dictionary<string,ContentBlock[]> Previews) Word(string path)
    {
        WordDocuments.CheckPackage(path);
        using var doc = WordprocessingDocument.Open(path,false);
        var body = doc.MainDocumentPart?.Document?.Body ?? throw new ApiException(422,"Word 缺少正文");
        foreach (var element in WordDocuments.BodyBlocks(XElement.Parse(body.OuterXml).Elements()))
            ReadBlock(WordDocuments.Block(element));
        return Finish();
    }
    public (PrepDocument Document, Dictionary<string,ContentBlock[]> Previews) Personal(ResearchDraft draft)
    {
        foreach (var section in draft.Template.Sections.Concat(draft.Items.Select(q=>q.Section)).Distinct()) {
            var items = draft.Items.Where(q=>q.Section==section).ToArray();
            var note = draft.Notes.GetValueOrDefault(section,"");
            if (note.Length==0 && items.Length==0) continue;
            var label = HeadingTopic(section);
            Section(section,label.Length>0 ? label : Generic.IsMatch(section) ? "" : section);
            if (note.Length>0) AddRow(false,note,"","",[],[]);
            foreach (var q in items) {
                if (q.Blocks.Any(b=>HeadingTopic(b.Text).Length>0)) {
                    for (int i=0;i<q.Blocks.Length;i++) ReadBlock(q.Blocks[i],i==0 && !q.Label.Contains("待定"));
                    FlushRow();
                    if (rows.Count>0) rows[^1]=rows[^1] with { Answer=q.Answer, Analysis=q.Analysis, ResearchItemId=q.Id };
                } else AddRow(!q.Label.Contains("待定"),q.Stem,q.Answer,q.Analysis,q.Knowledge,q.Blocks,q.Id);
            }
        }
        return Finish();
    }
    (PrepDocument,Dictionary<string,ContentBlock[]>) Finish()
    {
        Section("","");
        return (new(source,version,modules.ToArray()),previews);
    }
}
