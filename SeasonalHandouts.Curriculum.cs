using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Siyue;

public sealed partial class SeasonalHandouts
{
    public sealed record CurriculumSource(string Id, string Kind, string Title, string Locator, string Use,
        string? Version = null, string? Sha256 = null, string? License = null);
    public sealed record GraphConcept(string SourceId, string Subject, string Stage, string Key, string Uid, string Title);
    public sealed record CurriculumPage(int PrintedPage, int? PdfPage = null, int? ReaderPage = null);
    public sealed record StandardItem(string Id, string SourceId, string Subject, string Stage, string Section,
        string Summary, CurriculumPage Page);
    public sealed record CurriculumEdition(string Id, string SourceId, string Label, string Subject, string Stage,
        int Grade, string Volume, string? EditionNote = null);
    public sealed record CurriculumUnit(string Id, string EditionId, int Order, string Label, string[] AssumedSkills);
    public sealed record CurriculumLink(string CardId, string UnitId, string StandardId, string StandardFit, string Status,
        CurriculumPage? Page = null, string? AuditNote = null);
    public sealed record CurriculumSkill(string Id, string Subject, string Stage, string Title);
    public sealed record CurriculumPrerequisite(string SkillId, string Reason);
    public sealed record KnowledgeCard(string Id, string GraphKey, string Title, string Mastery, string Judgment,
        string[] Exclusions, CurriculumPrerequisite[] Prerequisites, string Status, string[]? ExcludedSkills = null, string? ReviewedBy = null);
    public sealed record CurriculumPack(int Schema, string Version, CurriculumSource[] Sources, GraphConcept[] Concepts,
        StandardItem[] Standards, CurriculumEdition[] Editions, CurriculumUnit[] Units, CurriculumLink[] Links,
        CurriculumSkill[] Skills, KnowledgeCard[] Cards);
    public sealed record ArchiveTag(string BlockId, string Primary, string[] Supporting, string[] RequiredSkills,
        string Status, string Digest, string? ReviewedBy = null);
    public sealed record ArchiveTags(int Schema, string CurriculumVersion, ArchiveTag[] Tags);
    sealed record CardScope(string CardId, string Mastery, string Judgment, string[] Exclusions,
        string[] AssumedSkills, string[] Prerequisites);
    sealed record CurriculumSlotScope(KnowledgeCard Card, CardScope Scope, HashSet<string> Eligible, string Version);

    static readonly Regex HexHash = new("^[0-9a-fA-F]{64}$",RegexOptions.CultureInvariant);
    static readonly Regex GraphUid = new("^[0-9a-f]{16}$",RegexOptions.CultureInvariant);
    static readonly Regex LocalKey = new("^[a-z0-9][a-z0-9.-]{0,127}$",RegexOptions.CultureInvariant);
    static void CurriculumCheck(bool valid) => Guard.That(valid,"课程证据库格式、用途或引用不符；试点已停止",503);
    static bool PageOk(CurriculumPage? page) => page is {PrintedPage:>0} && (page.PdfPage is null or >0) &&
        (page.ReaderPage is null or >0) && (page.PdfPage is null || page.ReaderPage is null);
    static bool NoteOk(string? text,int max=500) => !string.IsNullOrWhiteSpace(text) && text.Length<=max;

    public static void ValidateCurriculum(CurriculumPack data)
    {
        CurriculumCheck(data.Schema==1 && LocalKey.IsMatch(data.Version));
        static Dictionary<string,T> Index<T>(IEnumerable<T> rows,Func<T,string> key) {
            var result=new Dictionary<string,T>(StringComparer.Ordinal);
            foreach (var row in rows) CurriculumCheck(row is not null && LocalKey.IsMatch(key(row!)) && result.TryAdd(key(row!),row!));
            return result;
        }
        var sources=Index(data.Sources,s=>s.Id);
        var concepts=Index(data.Concepts,c=>c.Key);
        var standards=Index(data.Standards,s=>s.Id);
        var editions=Index(data.Editions,e=>e.Id);
        var units=Index(data.Units,u=>u.Id);
        var skills=Index(data.Skills,s=>s.Id);
        var cards=Index(data.Cards,c=>c.Id);
        foreach (var s in sources.Values) {
            CurriculumCheck(NoteOk(s.Title) && Uri.TryCreate(s.Locator,UriKind.Absolute,out var uri) && uri.Scheme=="https");
            CurriculumCheck(s.Kind switch {
                "graph" => s.Use=="anchor" && NoteOk(s.Version) && HexHash.IsMatch(s.Sha256 ?? "") && s.License=="CC-BY-SA-4.0",
                "standard" or "textbook" => s.Use=="evidence-metadata" && (s.Sha256 is null || HexHash.IsMatch(s.Sha256)),
                "reference" => s.Use=="research-only",
                _=>false
            });
        }
        foreach (var c in concepts.Values)
            CurriculumCheck(sources.GetValueOrDefault(c.SourceId)?.Kind=="graph" && GraphUid.IsMatch(c.Uid) &&
                LocalKey.IsMatch(c.Subject) && LocalKey.IsMatch(c.Stage) &&
                c.Key.StartsWith(c.Subject+"."+c.Stage+".",StringComparison.Ordinal) && NoteOk(c.Title));
        foreach (var s in standards.Values)
            CurriculumCheck(sources.GetValueOrDefault(s.SourceId)?.Kind=="standard" && LocalKey.IsMatch(s.Subject) &&
                LocalKey.IsMatch(s.Stage) && NoteOk(s.Section) && NoteOk(s.Summary) && PageOk(s.Page));
        foreach (var e in editions.Values)
            CurriculumCheck(sources.GetValueOrDefault(e.SourceId)?.Kind=="textbook" && NoteOk(e.Label) && NoteOk(e.Volume) &&
                LocalKey.IsMatch(e.Subject) && LocalKey.IsMatch(e.Stage) && e.Grade is >=1 and <=12);
        CurriculumCheck(units.Values.Select(u=>(u.EditionId,u.Order)).Distinct().Count()==units.Count);
        foreach (var s in skills.Values)
            CurriculumCheck(LocalKey.IsMatch(s.Subject) && LocalKey.IsMatch(s.Stage) && NoteOk(s.Title) && !cards.ContainsKey(s.Id));
        foreach (var c in cards.Values) {
            CurriculumCheck(concepts.TryGetValue(c.GraphKey,out var graph) && NoteOk(c.Title,160) && NoteOk(c.Mastery) &&
                NoteOk(c.Judgment) && c.Exclusions.Length>0 && c.Exclusions.All(x=>NoteOk(x)) &&
                (c.Status=="draft" || c.Status=="approved" && NoteOk(c.ReviewedBy,120)) &&
                c.Prerequisites.Select(x=>x.SkillId).Distinct().Count()==c.Prerequisites.Length &&
                (c.ExcludedSkills ?? []).All(s=>s!=c.Id && InScope(s,graph.Subject,graph.Stage) && !c.Prerequisites.Any(p=>p.SkillId==s)) &&
                c.Prerequisites.All(p=>p.SkillId!=c.Id && NoteOk(p.Reason) && InScope(p.SkillId,graph.Subject,graph.Stage)));
        }
        var visited=new HashSet<string>();
        var active=new HashSet<string>();
        foreach (var id in cards.Keys) Visit(id);
        foreach (var u in units.Values)
            CurriculumCheck(editions.TryGetValue(u.EditionId,out var e) && u.Order>0 && NoteOk(u.Label) &&
                u.AssumedSkills.Distinct().Count()==u.AssumedSkills.Length && u.AssumedSkills.All(s=>InScope(s,e.Subject,e.Stage)));
        CurriculumCheck(data.Links.Select(l=>(l.CardId,units.GetValueOrDefault(l.UnitId)?.EditionId)).Distinct().Count()==data.Links.Length);
        foreach (var l in data.Links) {
            CurriculumCheck(cards.ContainsKey(l.CardId) && units.ContainsKey(l.UnitId) && standards.ContainsKey(l.StandardId));
            var graph=concepts[cards[l.CardId].GraphKey];
            var unit=units[l.UnitId];
            var e=editions[unit.EditionId];
            var item=standards[l.StandardId];
            CurriculumCheck((graph.Subject,graph.Stage)==(e.Subject,e.Stage) && (item.Subject,item.Stage)==(e.Subject,e.Stage) &&
                l.StandardFit is "direct" or "supports" && l.Status switch {
                    "body-verified" => PageOk(l.Page) && NoteOk(e.EditionNote) && NoteOk(l.AuditNote) &&
                        (l.Page!.PdfPage is null || HexHash.IsMatch(sources[e.SourceId].Sha256 ?? "")),
                    "pending" or "directory-only" => l.Page is null,
                    _=>false
                });
        }

        bool InScope(string id,string subject,string stage) =>
            skills.TryGetValue(id,out var s) ? (s.Subject,s.Stage)==(subject,stage) :
            cards.TryGetValue(id,out var c) && concepts.TryGetValue(c.GraphKey,out var graph) &&
            (graph.Subject,graph.Stage)==(subject,stage);
        void Visit(string id) {
            if (visited.Contains(id)) return;
            CurriculumCheck(active.Add(id));
            foreach (var p in cards[id].Prerequisites.Where(p=>cards.ContainsKey(p.SkillId))) Visit(p.SkillId);
            active.Remove(id);
            visited.Add(id);
        }
    }

    static T CurriculumFile<T>(string file) where T:class =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(file),Json.Options)
        ?? throw new ApiException(503,"课程证据库为空");

    CurriculumPack? ReadCurriculum()
    {
        if (!config.GetValue("SeasonalHandouts:CurriculumEnabled",false)) return null;
        try {
            var path=config["SeasonalHandouts:CurriculumPack"];
            CurriculumCheck(!string.IsNullOrWhiteSpace(path));
            var pack=CurriculumFile<CurriculumPack>(path!);
            ValidateCurriculum(pack);
            return pack;
        } catch (Exception e) when (e is IOException or JsonException or ArgumentException or NullReferenceException or UnauthorizedAccessException) {
            throw new ApiException(503,"课程证据库无法读取");
        }
    }

    ArchiveTags? ReadTags(CurriculumPack pack)
    {
        var path=config["SeasonalHandouts:CurriculumTags"];
        if (string.IsNullOrWhiteSpace(path)) return null;
        try {
            var tags=CurriculumFile<ArchiveTags>(path);
            var cards=pack.Cards.Select(c=>c.Id).ToHashSet(StringComparer.Ordinal);
            var skills=pack.Skills.Select(s=>s.Id).Concat(cards).ToHashSet(StringComparer.Ordinal);
            CurriculumCheck(tags.Schema==1 && tags.CurriculumVersion==pack.Version &&
                tags.Tags.Select(t=>t.BlockId).Distinct().Count()==tags.Tags.Length);
            foreach (var tag in tags.Tags)
                CurriculumCheck(LocalKey.IsMatch(tag.BlockId) && skills.Contains(tag.Primary) &&
                    tag.Supporting.All(x=>x!=tag.Primary && skills.Contains(x)) && tag.RequiredSkills.All(skills.Contains) &&
                    HexHash.IsMatch(tag.Digest) && (tag.Status=="draft" || tag.Status=="approved" && NoteOk(tag.ReviewedBy,120)));
            return tags;
        } catch (Exception e) when (e is IOException or JsonException or ArgumentException or NullReferenceException or UnauthorizedAccessException) {
            throw new ApiException(503,"题目标签库无法读取");
        }
    }

    // Bind a decision to exact displayed crop bytes and the exact text submitted for review.
    // Do not read other files, and never trust a file name from a tag.
    public static string? ArchiveContentDigest(Block block,string imageRoot)
    {
        if (block.Images.Length==0 || block.Images.Length>30) return null;
        try {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var header=JsonSerializer.Serialize(new {block.Id,block.Role,block.Label,block.Excerpt,Text=block.ReviewText??block.Excerpt,block.Images},Json.Options);
            hash.AppendData(Encoding.UTF8.GetBytes(header));
            foreach (var image in block.Images) {
                if (!ImageName.IsMatch(image.Name)) return null;
                using var file=File.OpenRead(Path.Combine(imageRoot,image.Name));
                if (file.Length is <=0 or >MaxReviewImageBytes) return null;
                hash.AppendData(SHA256.HashData(file));
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static bool HasCurriculum(Plan plan) => plan.EditionId is not null ||
        plan.Lectures.Any(l=>l.ProgressUnitId is not null || l.Modules.Any(m=>m.CardId is not null));

    static void ValidateCurriculumOutline(Plan plan,CurriculumPack? pack)
    {
        if (!HasCurriculum(plan)) return;
        Guard.That(pack is not null,"课程证据试点未启用；绑定大纲不会按旧规则静默生成",422);
        var edition=pack.Editions.SingleOrDefault(e=>e.Id==plan.EditionId);
        Guard.That(edition is {Subject:"mathematics",Stage:"junior"},"请先选择试点数学教材版本",422);
        foreach (var lecture in plan.Lectures) {
            Guard.That(lecture.ProgressUnitId is null || pack.Units.Any(u=>u.EditionId==edition.Id && u.Id==lecture.ProgressUnitId),
                "授课进度与教材版本不一致，请重新选择",422);
            var bound=lecture.Modules.Where(m=>m.CardId is not null).ToArray();
            Guard.That(bound.All(m=>pack.Cards.Any(c=>c.Id==m.CardId && pack.Concepts.Any(n=>n.Key==c.GraphKey &&
                (n.Subject,n.Stage)==(edition.Subject,edition.Stage)))), "知识点卡与教材学科或学段不一致",422);
            Guard.That(bound.Select(m=>m.CardId).Distinct().Count()==bound.Length,"同一讲不能重复绑定同一张知识点卡",422);
        }
    }

    Dictionary<string,CurriculumSlotScope>? CurriculumScopes(Plan plan,Lecture lecture,Catalog catalog,string imageRoot,bool vision)
    {
        if (lecture.Modules.All(m=>m.CardId is null)) return null;
        var pack=ReadCurriculum();
        ValidateCurriculumOutline(plan,pack);
        var progress=pack!.Units.SingleOrDefault(u=>u.Id==lecture.ProgressUnitId);
        Guard.That(progress is not null,"本讲绑定了知识点卡，请先选择授课进度",422);
        var units=pack.Units.Where(u=>u.EditionId==plan.EditionId && u.Order<=progress.Order).ToDictionary(u=>u.Id);
        var verified=pack.Links.Where(l=>l.Status=="body-verified" && units.ContainsKey(l.UnitId)).ToDictionary(l=>l.CardId);
        var cards=pack.Cards.ToDictionary(c=>c.Id);
        var explicitSkills=units.Values.SelectMany(u=>u.AssumedSkills).ToHashSet(StringComparer.Ordinal);
        var allowed=explicitSkills.Where(id=>!cards.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
        // A skill is not made a prerequisite just because its chapter comes first.
        // A card-backed skill needs both an explicit scope entry and verified evidence.
        allowed.UnionWith(explicitSkills.Where(id=>cards.TryGetValue(id,out var c) && c.Status=="approved" && verified.ContainsKey(id)));
        var labels=pack.Skills.ToDictionary(s=>s.Id,s=>s.Title);
        foreach (var c in pack.Cards) labels.Add(c.Id,c.Title);
        var result=new Dictionary<string,CurriculumSlotScope>(StringComparer.Ordinal);
        foreach (var (module,i) in lecture.Modules.Select((m,i)=>(m,i+1))) {
            if (module.CardId is not { } id) continue;
            var card=cards[id];
            Guard.That(card.Status=="approved",$"「{card.Title}」尚未经教研确认，不能按本卡生成",422);
            Guard.That(verified.ContainsKey(id),$"「{card.Title}」在所选教材及本讲进度内没有核验过的正文页，不能按本卡生成",422);
            Guard.That(card.Prerequisites.All(p=>allowed.Contains(p.SkillId)),
                $"「{card.Title}」的必需先修尚未纳入当前进度，请核对授课范围",422);
            var scope=new CardScope(id,card.Mastery,card.Judgment,card.Exclusions,
                allowed.Order(StringComparer.Ordinal).Select(s=>labels[s]).ToArray(),
                card.Prerequisites.Select(p=>labels[p.SkillId]+"："+p.Reason).ToArray());
            result.Add(SlotId(i),new(card,scope,[],pack.Version));
        }
        foreach (var tag in ReadTags(pack)?.Tags ?? []) {
            if (tag.Status!="approved" || tag.Supporting.Concat(tag.RequiredSkills).Any(s=>s!=tag.Primary && !allowed.Contains(s)) ||
                (!catalog.Blocks.TryGetValue(tag.BlockId,out var block) || !vision && !CanReviewOriginalText(block))) continue;
            var slot=result.Values.SingleOrDefault(s=>s.Card.Id==tag.Primary);
            if (slot is not null && !tag.RequiredSkills.Concat(tag.Supporting).Intersect(slot.Card.ExcludedSkills ?? []).Any() &&
                string.Equals(ArchiveContentDigest(block,imageRoot),tag.Digest,StringComparison.OrdinalIgnoreCase))
                slot.Eligible.Add(tag.BlockId);
        }
        return result;
    }

    object? CurriculumOptions()
    {
        var pack=ReadCurriculum();
        if (pack is null) return null;
        var editions=pack.Editions.Where(e=>e.Subject=="mathematics" && e.Stage=="junior").ToArray();
        var concepts=pack.Concepts.Where(c=>c.Subject=="mathematics" && c.Stage=="junior").Select(c=>c.Key).ToHashSet();
        return new {
            pack.Version,editions,
            units=pack.Units.Where(u=>editions.Any(e=>e.Id==u.EditionId)).OrderBy(u=>u.Order)
                .Select(u=>new {u.Id,u.EditionId,u.Order,u.Label}),
            cards=pack.Cards.Where(c=>concepts.Contains(c.GraphKey)).Select(c=>new {c.Id,c.Title,c.Status,c.Mastery,c.Judgment,c.Exclusions,
                prerequisites=c.Prerequisites.Select(p=>new { title=pack.Skills.SingleOrDefault(s=>s.Id==p.SkillId)?.Title ??
                    pack.Cards.Single(k=>k.Id==p.SkillId).Title,p.Reason })}),
            links=pack.Links.Where(l=>editions.Any(e=>e.Id==pack.Units.Single(u=>u.Id==l.UnitId).EditionId)).Select(l=>new {
                l.CardId,l.UnitId,l.Status,l.Page,l.StandardFit,l.AuditNote,
                standard=pack.Standards.Single(s=>s.Id==l.StandardId)
            }),
            sources=pack.Sources.Where(s=>s.Use=="evidence-metadata")
        };
    }
}
