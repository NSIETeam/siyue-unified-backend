using DocumentFormat.OpenXml.Packaging;
using System.Xml.Linq;
using System.Security.Cryptography;
using UglyToad.PdfPig;
namespace Siyue;
public partial class WordDocuments {
    public async Task<(string Docx,string Pdf)> MaterialPaperPdf(ExportDocument document,string dir,CancellationToken ct) {
        var snapshot=Json.Read<MaterialPaperSnapshot>(document.SnapshotJson);var questions=snapshot.Questions;
        if(snapshot.ModuleLayout != null) return await ModulePaperPdf(snapshot, snapshot.ModuleLayout, dir, ct);
        string Header(int i) => snapshot.StudentCopy ? (i+1)+"." : "例"+(i+1)+"：";
        Guard.That(questions.Length is >0 and <=50,"选题讲义内容无效",422);
        var paths=new Dictionary<string,string>();
        foreach(var item in questions){if(paths.ContainsKey(item.SourceKey))continue;var path=await Materialize(item.SourceKey,dir,"context-"+paths.Count+".docx",ct);WordDocuments.CheckPackage(path);if(item.SourceHash!=null){await using var bytes=File.OpenRead(path);Guard.That(System.Convert.ToHexStringLower(await SHA256.HashDataAsync(bytes,ct))==item.SourceHash,"题目原稿已变化，请重新选题",409);}paths[item.SourceKey]=path;}
        List<XElement> Content(MainDocumentPart main,int i){using var source=WordprocessingDocument.Open(paths[questions[i].SourceKey],false);var content=ComposeBlocks(main,source.MainDocumentPart!,Json.Read<ContentBlock[]>(questions[i].BlocksJson),"bank"+i,Header(i),360,0,BookletWidth*635L,true);if(snapshot.KnowledgePoints is { } knowledge && knowledge.Length==questions.Length)content.Insert(0,P("知识点："+knowledge[i],size:"20",line:260,after:60));return content;}
        var measure=Path.Combine(dir,"paper-measure.docx");
        using(var doc=WordprocessingDocument.Create(measure,DocumentFormat.OpenXml.WordprocessingDocumentType.Document)){
            var main=doc.AddMainDocumentPart();var body=new XElement(W+"body");for(var i=0;i<questions.Length;i++){if(i>0)body.Add(Break());body.Add(LayoutMarker("BANKSTART"+i));body.Add(Content(main,i));if(!snapshot.StudentCopy)body.Add(P("来源："+questions[i].Source,line:240,after:0));body.Add(LayoutMarker("BANKSTOP"+i));}body.Add(BookletSection(11906));Write(main,new XElement(W+"document",new XAttribute(XNamespace.Xmlns+"w",W),body));
        }
        var heights=new int[questions.Length];
        using(var pdf=PdfDocument.Open(await Convert(measure,"pdf",dir,ct))){var marks=pdf.GetPages().SelectMany(p=>p.GetWords().Where(w=>w.Text.StartsWith(MarkerPrefix+"BANK")).Select(w=>new{w.Text,Page=p.Number,Y=p.Height-w.BoundingBox.Bottom})).ToArray();for(var i=0;i<questions.Length;i++){var start=marks.SingleOrDefault(m=>m.Text==MarkerPrefix+"BANKSTART"+i);var stop=marks.SingleOrDefault(m=>m.Text==MarkerPrefix+"BANKSTOP"+i);Guard.That(start!=null&&stop!=null,"题目分页测量失败",422);heights[i]=(int)Math.Ceiling(((stop!.Page-start!.Page)*(ClassroomPageHeight/20d)+stop.Y-start.Y)*20)+200;}}
        // Same house rule: a prompt beyond half a usable page stands alone;
        // two smaller consecutive prompts share a page. Never shrink or crop content.
        const int headerReserve=1500;var available=ClassroomPageHeight-headerReserve;var pages=new List<int[]>();
        for(var i=0;i<questions.Length;){var count=i+1<questions.Length&&heights[i]<=available/2-200&&heights[i+1]<=available/2-200?2:1;pages.Add(Enumerable.Range(i,count).ToArray());i+=count;}
        var output=Path.Combine(dir,"selected-handout.docx");
        using(var doc=WordprocessingDocument.Create(output,DocumentFormat.OpenXml.WordprocessingDocumentType.Document)){
            var main=doc.AddMainDocumentPart();var body=new XElement(W+"body");
            for(var n=0;n<pages.Count;n++){
                if(n>0)body.Add(Break());body.Add(P(snapshot.Title,line:420,after:100));body.Add(P("讲次："+(snapshot.Lecture.Length>0?snapshot.Lecture:"________")+"    日期："+snapshot.Date+"    姓名：________",line:300,after:160));
                foreach(var i in pages[n]){body.Add(Content(main,i));if(!snapshot.StudentCopy)body.Add(P("来源："+questions[i].Source,line:240,after:0));if(pages[n].Length==2&&i==pages[n][0])body.Add(Spacer(Math.Max(300,available/2-heights[i]-150)));}
            }
            body.Add(BookletSection(11906));Write(main,new XElement(W+"document",new XAttribute(XNamespace.Xmlns+"w",W),new XAttribute(XNamespace.Xmlns+"r",R),body));
        }
        var rendered=await Convert(output,"pdf",dir,ct);Guard.That(heights.Any(h=>h>available)||PageCount(rendered)<=pages.Count,"题目分页超出预期，请缩短讲义标题后重试",422);return(output,rendered);
    }
}
