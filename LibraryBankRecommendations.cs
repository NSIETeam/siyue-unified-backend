using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
namespace Siyue;

public interface ILibraryBankRecommendations {
    Task<LibraryRecommendationResult> Find(LibraryCanonicalQuestion source,Guid editionId,Guid occurrenceId,CancellationToken ct);
    Task<LibraryCanonicalQuestion> Resolve(string candidateId,Guid editionId,Guid occurrenceId,CancellationToken ct);
}
public sealed class LibraryBankRecommendations(Data main, IMemoryCache cache, Access access,
    LibraryCanonicalImport importer, LibraryEditDb db) : ILibraryBankRecommendations {
    sealed record Ticket(Guid Actor,Guid Edition,Guid Occurrence,string Stem,string Subject,string Stage,string Grade,string[] Tags,string Source,string BankId);
    public async Task<LibraryRecommendationResult> Find(LibraryCanonicalQuestion source,Guid editionId,Guid occurrenceId,CancellationToken ct) {
        var tags = Json.Read<string[]>(source.TagsJson);
        var term = tags.FirstOrDefault(tag => !string.IsNullOrWhiteSpace(tag) && tag is not "综合" and not "未标注")
            ?? source.Text.Trim();
        if (term.Length < 2) return new("no_match", "缺少可用于匹配的题干或知识点", []);
        if (term.Length > 120) term = term[..120];
        try {
            var matchesFromBank = await TeachingBank.Recommend(new(source.Subject, source.Stage, term, "", 12, []), main, access, ct);
            using var doc = JsonDocument.Parse(Json.Write(matchesFromBank)); var result=new List<LibraryRecommendation>();
            if(!doc.RootElement.TryGetProperty("matches",out var matches))return new("unavailable","题库结果格式异常",[]);
            foreach(var match in matches.EnumerateArray().Take(6)) {
                var q=match.GetProperty("question"); string S(string key)=>q.TryGetProperty(key,out var x)&&x.ValueKind==JsonValueKind.String?x.GetString()??"":"";
                string[] A(string key)=>q.TryGetProperty(key,out var x)&&x.ValueKind==JsonValueKind.Array?x.EnumerateArray().Where(v=>v.ValueKind==JsonValueKind.String).Select(v=>v.GetString()!).ToArray():[];
                if(S("subject")!=source.Subject||S("stage")!=source.Stage)continue;
                var grade=S("grade"); if(source.Grade.Length>0&&grade.Length>0&&grade!="未标注"&&grade!=source.Grade)continue;
                if (S("stem").Trim() == source.Text.Trim() || S("stemFull").Trim() == source.Text.Trim()) continue;
                var stem=string.Join("\n",new[]{S("materialText"),S("stemFull")}.Where(x=>x.Length>0));
                var image=A("images").Length>0||S("imageKey").Length>0||q.TryGetProperty("diagram",out var diagram)&&diagram.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                // Until a bank formula/image is imported with a verified render context, do not claim it can be exported faithfully.
                var unsupported=image||stem.Contains('<')||stem.Contains('\\')||stem.Contains('$')||stem.Length==0||stem.Length>20000;
                var token="bank:"+Guid.NewGuid().ToString("N");
                var ticket=new Ticket(access.User.Id,editionId,occurrenceId,stem,S("subject"),S("stage"),grade,A("tags"),S("source"),S("id"));
                if(!unsupported)cache.Set(token,ticket,TimeSpan.FromMinutes(15));
                var reasons=match.TryGetProperty("reasons",out var r)?r.EnumerateArray().Select(x=>x.GetString()??"").ToArray():new[]{"教研室公共题库匹配"};
                result.Add(new(token,stem,ticket.Subject,ticket.Stage,ticket.Grade,ticket.Tags,match.TryGetProperty("score",out var score)?Math.Clamp(score.GetDouble(),0,1):0,reasons,"教研室公共题库："+ticket.Source,!unsupported,unsupported?"本题含尚未校验的公式或图形，暂不能生成完整替换稿":null));
            }
            return new(result.Count>0?"matched":"no_match","暂未找到足够相关的题目",result.ToArray());
        } catch(Exception e) when(e is System.Data.Common.DbException or JsonException || e is TaskCanceledException&&!ct.IsCancellationRequested) {return new("unavailable","教研室公共题库暂不可用；讲义库候选仍可查看",[]);}
    }
    public async Task<LibraryCanonicalQuestion> Resolve(string candidateId,Guid editionId,Guid occurrenceId,CancellationToken ct) {
        Guard.That(cache.TryGetValue<Ticket>(candidateId,out var ticket)&&ticket!=null&&ticket.Actor==access.User.Id&&ticket.Edition==editionId&&ticket.Occurrence==occurrenceId,"候选已过期，请重新选择",409);
        var target=await db.Editions.AsNoTracking().SingleAsync(x=>x.Id==editionId,ct);
        var canonical=await importer.PlainBankQuestion(ticket.Stem,ticket.Subject,ticket.Stage,ticket.Grade,ticket.Tags,Json.Write(new{kind="existing-question-bank",id=ticket.BankId,source=ticket.Source,requiresTeacherReview=true}),ct,target);
        return LibraryEditing.WithContext(canonical,ticket.Subject,ticket.Stage,ticket.Grade,ticket.Tags);
    }
}
