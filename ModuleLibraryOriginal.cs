using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
namespace Siyue;

public sealed partial class ModuleLibrary
{
    sealed record OriginalPart(ContentBlock[] Blocks,string? Master,string Label,string Revision,string? RichText);
    readonly Dictionary<(string Book,string Module,string Id),OriginalPart> parts=[];
    readonly Dictionary<string,(string Key,string Hash)> frozen=[];
    static readonly HashSet<string> TemplateHeadings=ResearchTemplates.BuiltIn.SelectMany(t=>t.Sections)
        .Concat(["课堂练习","例题","练习","课后练习","知识小结","随堂检测","拓展提高","知识精讲","例题精讲","课前预习","本讲回顾"]).ToHashSet();
    static string? Heading(XElement xml,string text)
    {
        if(text.Length is 0 or >100)return null;
        var stripped=text.Trim('【','】','[',']',' ','：',':');
        var name=Regex.Replace(stripped,@"^(?:(?:模块|板块)\s*[一二三四五六七八九十0-9]+[、.．：:）)\s\-]*|[一二三四五六七八九十]+[、.．]\s*)","");
        var style=(string?)xml.Element(WordDocuments.W+"pPr")?.Element(WordDocuments.W+"pStyle")?.Attribute(WordDocuments.W+"val")??"";
        if(TemplateHeadings.Contains(name)||PrepDocuments.HeadingTopic(text)!=""||name!=stripped||
            style.StartsWith("Heading",StringComparison.OrdinalIgnoreCase)||style.StartsWith("标题")||style is "SiyuePdfContext" or "SiyuePdfHeading")
            return name.Length>0?name:stripped;
        return null;
    }
    static bool Visual(ContentBlock b)=>b.Kind=="table"||XElement.Parse(b.Xml).DescendantsAndSelf()
        .Any(x=>x.Name.LocalName is "drawing" or "pict" or "oMath" or "oMathPara" or "object" or "tbl");
    static ContentBlock[] Plain(string text)=>text.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line=>WordDocuments.Block(
        new XElement(WordDocuments.W+"p",new XElement(WordDocuments.W+"r",new XElement(WordDocuments.W+"t",line))))).ToArray();
    ModuleLibraryQuestion Register(Source s,string mid,string partId,string label,ContentBlock[] blocks,string? master,string? viewText=null,string? richText=null)
    {
        var id="prep-"+s.Card.Id+"-"+partId;
        var rev=LibraryObjects.Sha(s.Version+"|"+s.Key+"|"+Json.Write(blocks)+"|"+richText);
        parts[(s.Card.Id,mid,id)]=new(blocks,master,label,rev,richText);
        var complex=richText!=null||blocks.Any(Visual);
        return new(id,rev,label,viewText??string.Join("\n",blocks.Select(b=>b.Text)).Trim(),complex,
            complex?"/module-library/books/"+s.Card.Id+"/images?moduleId="+mid+"&questionId="+id+"&revision="+rev:null);
    }
    async Task<string?> Master(Source s,CancellationToken ct)
    {
        var key=s.Key;
        var ext=Path.GetExtension(s.File).ToLowerInvariant();
        if(s.Handout is {NormalizedKey.Length:>0} h && (ext!=".docx" || key.Length==0)){key=h.NormalizedKey;ext=".docx";}
        if(s.Book is { NormalizedKey.Length:>0 } b && (ext!=".docx" || key.Length==0)){key=b.NormalizedKey;ext=".docx";}
        if(key=="" || ext is not (".doc" or ".docx" or ".pdf" or ".png" or ".jpg" or ".jpeg"))return null;
        var dir=Path.Combine(labels.Root,"module-sources",LibraryObjects.Sha("module-source-v2|"+key+"|"+s.Version));
        var master=Path.Combine(dir,"source.docx");
        if(File.Exists(master))return master;
        await using var gate=await ResearchStore.Lock(dir,"source.lock",ct);
        if(File.Exists(master))return master;
        var work=Directory.CreateDirectory(Path.Combine(dir,Guid.NewGuid().ToString("N"))).FullName;
        try {
            var input=Path.Combine(work,"original"+ext);
            await using(var source=await objects.Get(key,ct))
            await using(var output=File.Create(input)){
                var buffer=new byte[81920];int n;
                while((n=await source.ReadAsync(buffer,ct))>0){
                    Guard.That(output.Position+n<=128*1024*1024,"原件超过模块解析大小限制",422);
                    await output.WriteAsync(buffer.AsMemory(0,n),ct);
                }
            }
            if(Regex.IsMatch(s.Version,"^[a-f0-9]{64}$")){
                await using var bytes=File.OpenRead(input);
                var actual=Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(bytes,ct));
                Guard.That(actual==s.Version,"原件指纹已变更，请重新核对",409);
            }
            string normalized;
            if(ext is ".png" or ".jpeg" or ".jpg"){
                var package=WordDocuments.CustomQuestionPackage("",await File.ReadAllBytesAsync(input,ct));
                normalized=Path.Combine(work,"page.docx");
                await File.WriteAllBytesAsync(normalized,package.Docx,ct);
                // The package's drawing paragraphs are separate from its placeholder context.
                using var doc=DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(normalized,true);
                var document=doc.MainDocumentPart!.Document!;
                document.Body!.InnerXml=string.Concat(package.Blocks.Select(block=>block.Xml));
                document.Save();
            }else normalized=ext switch{".docx"=>input,".doc"=>await words.Convert(input,"docx",work,ct),_=>await words.NormalizePdfHandout(input,work,ct)};
            WordDocuments.CheckPackage(normalized);File.Move(normalized,master);return master;
        }finally{Directory.Delete(work,true);}
    }
    static bool Unreadable(Exception e)=>e is IOException or ApiException {Status:400 or 409 or 422} or System.Xml.XmlException
        or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or System.ComponentModel.Win32Exception ||
        e is Amazon.S3.AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound };
    async Task<ModuleLibraryLecture[]> ReadOriginal(Source s,CancellationToken ct,ModuleLibraryLecture? known=null,
        IReadOnlyList<(LibraryWorkspaceQuestion Q,string Group)>? reviewed=null, bool requireReviewed=false,
        IReadOnlyDictionary<string,ContentBlock[]>? reviewedBlocks=null)
    {
        try {
            var master=await Master(s,ct);if(master==null)return [];
            var blocks=BookStructure.Read(master);
            var stored=s.Book!=null?Json.Read<BookSection[]>(s.Book.SectionsJson):[];
            var valid=stored.Where(l=>l.Kind=="lesson"&&l.Start>=0&&l.End>l.Start&&l.End<=blocks.Length).ToArray();
            if(s.Book!=null && s.Book.NormalizedKey!="" && Path.GetExtension(s.File).ToLowerInvariant()==".docx")valid=[]; // ranges refer to normalized XML
            var detected=valid.Length>0?valid:BookStructure.Detect(blocks).Where(x=>x.Kind=="lesson").ToArray();
            var ranges=known!=null?[new BookSection(0,blocks.Length,known.Sequence,known.Title)]:detected.Length>0?detected:
                [new BookSection(0,blocks.Length,1,s.Card.Title)];
            var lectures=new List<ModuleLibraryLecture>();
            foreach(var l in ranges){
                var lid=known?.Id??"l"+(lectures.Count+1);
                lectures.Add(new(lid,l.Sequence,l.Title,ParseModules(s,lid,blocks[l.Start..l.End],master,reviewed,requireReviewed,reviewedBlocks:reviewedBlocks)));
            }return lectures.ToArray();
        }catch(Exception ex)when(Unreadable(ex)){return [];}
    }
    static string TextKey(string text)=>Regex.Replace(WordDocuments.WithoutQuestionLabel(text.Trim()),@"\s+","").Trim();
    ModuleLibraryModule[] ParseModules(Source s,string lid,XElement[] blocks,string master,
        IReadOnlyList<(LibraryWorkspaceQuestion Q,string Group)>? reviewed,bool requireReviewed, Dictionary<int,(int End,LibraryWorkspaceQuestion? Item)>? annotated=null,
        IReadOnlyDictionary<string,ContentBlock[]>? reviewedBlocks=null)
    {
        var modules=new List<ModuleLibraryModule>();
        var qs=new List<ModuleLibraryQuestion>();var notes=new List<ModuleLibraryNote>();var row=new List<ContentBlock>();
        var seen=new HashSet<string>();var number=0;var question=false;var label="";var heading="讲内内容";
        string Mid()=>lid+"-m"+(modules.Count+1);
        void FlushRow(){
            if(row.Count==0)return;
            var rid=lid+"-r"+(++number);var text=string.Join("\n",row.Select(x=>x.Text));
            if(question){
                var normalized=TextKey(text);
                var remaining=reviewed?.Where(x=>!seen.Contains(x.Q.Question.Id)).ToArray()??[];
                var matches=remaining.Where(x=>normalized.Length>0&&TextKey(x.Q.Question.Text)==normalized).ToArray();
                if(matches.Length==0)matches=remaining.Where(x=>label!=""&&x.Q.Question.Label==label).ToArray();
                if(matches.Length==1){
                    var matched=matches[0].Q;qs.Add(BankQuestion(matched));seen.Add(matched.Question.Id);
                    // The reviewed question may end before the next printed question label.
                    var original=TextKey(matched.Question.Text);
                    var end=1;var prefix=TextKey(row[0].Text);
                    while(end<row.Count && prefix!=original && original.StartsWith(prefix,StringComparison.Ordinal)){
                        prefix+=TextKey(row[end++].Text);
                    }
                    if(original.Length>0 && prefix==original && end<row.Count){
                        // A trailing diagram can be part of the reviewed question even without visible text.
                        var layout=reviewedBlocks?.GetValueOrDefault(matched.Question.Id);
                        if(layout!=null && layout.Length<=row.Count &&
                           row.Take(layout.Length).Zip(layout).All(pair=>TextKey(pair.First.Text)==TextKey(pair.Second.Text)&&Visual(pair.First)==Visual(pair.Second)))
                            end=Math.Max(end,layout.Length);
                        var tail=row.Skip(end).ToArray();
                        if(tail.Length==0){row.Clear();question=false;label="";return;}
                        var p=Register(s,Mid(),rid+"-note","讲解",tail,master);notes.Add(new(p.Id,p.Revision,p.Text,qs.Count,p.HasPreview,p.PreviewPath));
                    }
                }
                else if(!requireReviewed)qs.Add(Register(s,Mid(),rid,label.Length==0?"题"+(qs.Count+1):label,row.ToArray(),master));
            }else{
                var p=Register(s,Mid(),rid,"讲解",row.ToArray(),master);notes.Add(new(p.Id,p.Revision,p.Text,qs.Count,p.HasPreview,p.PreviewPath));
            }
            row.Clear();question=false;label="";
        }
        void FlushModule(){
            FlushRow();
            if(qs.Count==0&&notes.Count==0)return;
            modules.Add(new(Mid(),heading,s.Card.Region,ModuleLevel(heading,s.Card.Title),qs.ToArray(),notes.Select(n=>n.Text).ToArray(),notes.ToArray()));
            qs.Clear();notes.Clear();
        }
        for(var index=0;index<blocks.Length;index++){
            if(annotated!=null&&annotated.TryGetValue(index,out var occurrence)){
                FlushRow();if(occurrence.Item!=null)qs.Add(BankQuestion(occurrence.Item));
                index=occurrence.End-1;continue;
            }
            var x=blocks[index];var b=WordDocuments.Block(x);var text=b.Text.Trim();
            if(text==""&&!Visual(b))continue;
            if(BookStructure.IsHeading(text))continue;
            var h=Heading(x,text);
            if(h!=null){FlushModule();heading=h;continue;}
            if(question && Regex.IsMatch(text,@"^\s*[【\[]?(?:方法点拨|知识回顾|方法总结|知识讲解|解题提示|教师提示|方法小结|思路点拨|小结|讲解)(?:[】\]：:]|\s+)"))
                FlushRow();
            var drawing=x.Descendants().FirstOrDefault(n=>n.Name.LocalName=="docPr");
            var num=x.Element(WordDocuments.W+"pPr")?.Element(WordDocuments.W+"numPr");
            if(WordDocuments.IsQuestionStart(text)||(string?)drawing?.Attribute("descr")=="question" ||
                num!=null && (string?)num.Element(WordDocuments.W+"ilvl")?.Attribute(WordDocuments.W+"val") is null or "0"){
                FlushRow();question=true;label=Regex.Match(text,@"^\s*[(【\[]?\s*(?:(?:例题?|练习?|变式|题)\s*)?[（(]?\d+[)）\]】：:.．、]?").Value.Trim().TrimEnd('.','．','、','：',':');
            }
            row.Add(b);
        }
        FlushModule();
        var rest=reviewed?.Where(x=>!seen.Contains(x.Q.Question.Id)).ToArray()??[];
        foreach(var group in Groups(s,lid+"-bank",rest))modules.Add(group);
        return modules.ToArray();
    }
    ModuleLibraryLecture[] DraftLectures(Source s,ResearchDraft draft)
    {
        var groups=new List<ModuleLibraryModule>();
        var source=Path.Combine(research.Dir(draft.Owner,draft.Id),"source.docx");
        foreach(var title in draft.Template.Sections.Concat(draft.Items.Select(q=>q.Section)).Distinct()){
            var section=draft.Items.Where(q=>q.Section==title).ToArray();
            var note=draft.Notes.GetValueOrDefault(title,"");
            if(section.Length==0 && note=="")continue;
            var mid="l1-m"+(groups.Count+1);var notes=new List<ModuleLibraryNote>();
            if(note.Length>0){var n=Register(s,mid,mid+"-note","讲解",Plain(note),null);notes.Add(new(n.Id,n.Revision,n.Text,0));}
            var qs=section.Select(item=>{
                var rich=item.Blocks.Length==0 && Regex.IsMatch(item.Stem,@"<[a-zA-Z/]|\$|\\\(|\\\[");
                var text=rich?System.Net.WebUtility.HtmlDecode(Regex.Replace(item.Stem,"<[^>]+>"," ")):item.Stem;
                return Register(s,mid,item.Id.ToString("N"),item.Label,item.Blocks.Length>0?item.Blocks:Plain(text),
                    File.Exists(source)?source:null,viewText:text,richText:rich?item.Stem:null);
            }).ToArray();
            var ds=section.Select(item=>Difficulty(item.Difficulty)).Where(v=>v!="未标注").Distinct().ToArray();
            groups.Add(new(mid,title,s.Card.Region,ds.Length==1?ds[0]:ModuleLevel(title,s.Card.Title),qs,notes.Select(n=>n.Text).ToArray(),notes.ToArray()));
        }return [new("l1",1,s.Card.Title,groups.ToArray())];
    }
    async Task<OriginalPart> ResolvePart(OriginalPart part,CancellationToken ct)
    {
        if(part.RichText==null)return part;
        var dir=Path.Combine(labels.Root,"module-rich",part.Revision);
        var master=Path.Combine(dir,"source.docx");
        if(!File.Exists(master)){
            await using var held=await ResearchStore.Lock(dir,"render.lock",ct);
            if(!File.Exists(master)){
                var work=Directory.CreateDirectory(Path.Combine(dir,Guid.NewGuid().ToString("N"))).FullName;
                try{
                    var path=await words.LocalModuleRich(part.RichText,work,ct);
                    File.Move(path,master);
                }finally{Directory.Delete(work,true);}
            }
        }
        return part with{Blocks=BookStructure.Read(master).Select(WordDocuments.Block).ToArray(),Master=master};
    }
    public async Task<MaterialPaperQuestion> FreezeOriginal(string bookId,string moduleId,string questionId,string revision,CancellationToken ct)
    {
        await Open(bookId,ct);
        Guard.That(parts.TryGetValue((bookId,moduleId,questionId),out var part)&&part.Revision==revision,"模块内容或原稿版本已更新，请刷新",409);
        var p=await ResolvePart(part!,ct); (string Key,string Hash) stored;
        if(p.Master!=null){
            if(!frozen.TryGetValue(p.Master,out stored)){
                Guard.That(new FileInfo(p.Master).Length<=128*1024*1024,"讲义文件过大",422);
                stored=await blobs.Put(await File.ReadAllBytesAsync(p.Master,ct),".docx",WordDocuments.DocxType,ct);frozen[p.Master]=stored;
            }
        }else {
            Guard.That(!p.Blocks.SelectMany(b=>WordDocuments.ImageReferences(b.Xml)).Any(),"模块缺少原图，请核对原稿",409);
            stored=await blobs.Put(WordDocuments.CustomQuestionPackage("讲义",null).Docx,".docx",WordDocuments.DocxType,ct);
        }
        return new(questionId,revision,p.Label,(await Allowed(bookId,ct)).Card.Title,stored.Key,stored.Hash,Json.Write(p.Blocks));
    }
    async Task<object> Images(string id,string moduleId,string questionId,string revision,CancellationToken ct)
    {
        await Open(id,ct);
        Guard.That(parts.TryGetValue((id,moduleId,questionId),out var item)&&item.Revision==revision,"题目版本已更新",409);
        item=await ResolvePart(item!,ct);
        if(item.Master==null || !item.Blocks.Any(Visual) && item.RichText==null)return new{images=Array.Empty<string>()};
        var dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"module-preview-"+Guid.NewGuid().ToString("N"))).FullName;
        try{
            var (pages,_)=await words.RenderQuestionPreview(item.Master,Guid.NewGuid(),null,item.Blocks,dir,ct);
            var s=await Allowed(id,ct);var urls=new List<string>();
            var scope=s.Card.Kind switch{"book"=>"book","handout"=>"handout","file"=>"upload",_=>null};
            foreach(var page in pages){
                var k=await blobs.Put(await File.ReadAllBytesAsync(page,ct),".png","image/png",ct);
                urls.Add(await files.Grant(k.Key,"image/png","模块预览.png",access.User.Id,courseId:s.Course,sourceKind:scope,sourceId:s.Id));
            }
            return new{images=urls};
        }finally{Directory.Delete(dir,true);}
    }
}


public partial class WordDocuments
{
    internal async Task<string> LocalModuleRich(string input,string dir,CancellationToken ct)
    {
        Guard.That(ResearchMedia.Sources(input).Length==0,"此题的图片只有外部链接，请上传含原图的讲义后生成",422);
        var path=Path.Combine(dir,"rich.docx");
        using var doc=DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(path,DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main=doc.AddMainDocumentPart();
        main.Document=new DocumentFormat.OpenXml.Wordprocessing.Document(new DocumentFormat.OpenXml.Wordprocessing.Body());
        var content=await ResearchContent(main,input,dir,"part","22",300,5800000,ct);
        main.Document.Body!.InnerXml=string.Concat(content.Select(x=>x.ToString(SaveOptions.DisableFormatting)));
        main.Document.Save();
        return path;
    }
}
