using Microsoft.EntityFrameworkCore;
namespace Siyue;
public static class LibraryEditEndpoints {
    public static void AddLibraryEditing(this IServiceCollection services,IConfiguration config,IHostEnvironment env) {
        services.AddDbContext<LibraryEditDb>(o=> {
            if(config["Database:Provider"]=="sqlite") {
                if(!env.IsDevelopment()&&!env.IsEnvironment("Testing"))throw new InvalidOperationException("SQLite仅用于测试");
                o.UseSqlite(config.GetConnectionString("Database")??"Data Source=.local/siyue.db");
            } else o.UseNpgsql(config.GetConnectionString("Database")??throw new InvalidOperationException("请配置数据库连接"));
        });
        services.AddMemoryCache();services.AddHttpContextAccessor();
        services.AddHttpClient("library-question-bank",c=>c.Timeout=TimeSpan.FromSeconds(15)).ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false});
        services.AddSingleton<LibraryRenderGate>();services.AddScoped<LibraryObjects>();services.AddScoped<LibraryCanonicalImport>();services.AddScoped<LibraryCanonicalReview>();services.AddScoped<LibraryEditionImport>();services.AddScoped<LibraryEditing>();
        services.AddScoped<ILibraryEditionRenderer,LibraryEditionRenderer>(); services.AddScoped<ILibraryBankRecommendations,LibraryBankRecommendations>();
    }
    public static void MapLibraryEditing(this WebApplication app) {
        app.MapGet("/api/material-versions/by-material/{materialId:guid}",(Guid materialId,LibraryEditing edit,CancellationToken ct)=>edit.Summary(materialId,ct));
        app.MapGet("/api/material-versions/{id:guid}",(Guid id,LibraryEditing edit,Files files,CancellationToken ct)=>edit.Detail(id,files,ct));
        app.MapGet("/api/material-versions/{id:guid}/file",async(Guid id,string format,LibraryEditing edit,Files files,LibraryObjects blobs,Access access,CancellationToken ct)=> {
            Guard.That(format is "docx" or "pdf","只支持Word或PDF");var edition=await edit.Edition(id,ct);var material=await edit.Authorize(edition.MaterialId,ct);
            var key=format=="docx"?edition.DocxKey:edition.PdfKey;var hash=format=="docx"?edition.DocxSha256:edition.PdfSha256;
            Guard.That(key.Length>0,"当前版本文件尚未准备好",409);await blobs.Read(key,hash,ct);
            var name=string.Concat(edition.Title.Where(c=>!char.IsControl(c)&&c!='/'&&c!='\\'));if(name.Length>100)name=name[..100];
            var fileName=$"{name}-v{edition.Number}.{format}";
            return new {fileName,url=await files.Grant(key,format=="pdf"?"application/pdf":WordDocuments.DocxType,fileName,staffId:access.User.Id,courseId:material.CourseId),expiresAt=Clock.Now.AddMinutes(10)};
        });
        app.MapGet("/api/material-versions/{id:guid}/questions/{occurrenceId:guid}/images",(Guid id,Guid occurrenceId,LibraryEditing edit,Files files,CancellationToken ct)=>edit.QuestionImages(id,occurrenceId,files,ct));
        app.MapGet("/api/material-versions/{id:guid}/questions/{occurrenceId:guid}/recommendations",(Guid id,Guid occurrenceId,LibraryEditing edit,CancellationToken ct)=>edit.Recommend(id,occurrenceId,ct));
        app.MapGet("/api/material-versions/{id:guid}/questions/{occurrenceId:guid}/candidates/{candidateId}/images",(Guid id,Guid occurrenceId,string candidateId,LibraryEditing edit,Files files,CancellationToken ct)=>edit.CandidateImages(id,occurrenceId,candidateId,files,ct));
        app.MapPost("/api/material-versions/{id:guid}/questions/{occurrenceId:guid}/replace",async(Guid id,Guid occurrenceId,LibraryReplacementRequest request,LibraryEditing edit,CancellationToken ct)=> {
            var after=await edit.Replace(id,occurrenceId,request,ct);return new {materialId=after.MaterialId,materialVersionId=after.Id,editionId=after.Id,number=after.Number,revision=after.Number};
        });
    }
}
