using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
namespace Siyue;
public sealed record LibraryArchiveImportInput(string SourceId,Guid ClassId,Guid? CourseId=null);
public sealed record LibraryArchiveImport(string SourceId,Guid BookId,Guid StaffId,Guid ClassId,Guid? CourseId,DateTimeOffset CreatedAt);
public static class LibraryArchiveImports {
    public static async Task<object> Import(LibraryArchiveImportInput input,HttpRequest request,Data db,Access access,IObjects objects,LibraryWorkspaceStore store,CancellationToken ct){
        access.Admin();await access.Class(input.ClassId,input.CourseId);var source=(await store.Archives(ct)).SingleOrDefault(s=>s.Id==input.SourceId)??throw new ApiException(404,"归档原稿不存在");
        var ext=Path.GetExtension(source.FileName).ToLowerInvariant();Guard.That(ext is ".pdf" or ".docx" or ".doc","此格式需要先用原软件导出 Word 或 PDF");Guard.That(source.Bytes is >0 and <=52_428_800,"原稿超过50MB，请先按讲次拆分");
        var name=LibraryWorkspaceStore.Hash(access.User.Id+":"+input.SourceId+":"+input.ClassId+":"+input.CourseId);
        await using var held=await ResearchStore.Lock(Path.Combine(store.Root,"import-locks"),name+".lock",ct);
        var old=await store.Read<LibraryArchiveImport?>("imports/"+name,null,ct);
        if(old!=null){var book=await db.BookImports.AsNoTracking().SingleOrDefaultAsync(b=>b.Id==old.BookId,ct);if(book!=null)return new{book.Id,book.State,reused=true};}
        await using var stream=await objects.Get(source.ObjectKey,ct);using var memory=new MemoryStream();await stream.CopyToAsync(memory,ct);Guard.That(memory.Length==source.Bytes&&LibraryObjects.Sha(memory.ToArray())==source.Sha256,"原稿指纹不符",409);memory.Position=0;
        var file=new FormFile(memory,0,memory.Length,"file",source.FileName){Headers=new HeaderDictionary(),ContentType=ext==".pdf"?"application/pdf":WordDocuments.DocxType};
        request.ContentType="multipart/form-data; boundary=library-archive";
        request.Form=new FormCollection(new Dictionary<string,StringValues>{{"originalName",source.FileName},{"splitMode","pages"},{"recognitionMode","named"}},new FormFileCollection{file});
        var result=await BookImports.Upload(input.ClassId,input.CourseId,request,db,access,objects);
        await store.Update<LibraryArchiveImport?>("imports/"+name,null,_=>new(input.SourceId,result.Id,access.User.Id,input.ClassId,input.CourseId,Clock.Now),ct);
        return new{result.Id,result.State,reused=false};
    }
    public static async Task<Dictionary<string,HashSet<string>>> Links(Data db,LibraryWorkspaceStore store,CancellationToken ct){
        var imports=await store.List<LibraryArchiveImport>("imports",ct);var ids=imports.Select(i=>i.BookId).Distinct().ToArray();var books=await db.BookImports.AsNoTracking().Where(b=>ids.Contains(b.Id)).ToDictionaryAsync(b=>b.Id,ct);var links=new Dictionary<string,HashSet<string>>();
        foreach(var i in imports){if(!books.TryGetValue(i.BookId,out var book))continue;if(!links.TryGetValue(i.SourceId,out var set)){set=[];links[i.SourceId]=set;}foreach(var section in Json.Read<BookSection[]>(book.SectionsJson).Where(s=>s.HandoutId.HasValue))set.Add("h:"+section.HandoutId);}
        foreach(var item in await store.Read("archive-status",Array.Empty<LibraryArchiveStatus>(),ct)){if(!links.TryGetValue(item.SourceId,out var set)){set=[];links[item.SourceId]=set;}set.Add("m:"+item.MaterialId);}
        return links;
    }
}
