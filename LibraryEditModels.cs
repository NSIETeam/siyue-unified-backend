using Microsoft.EntityFrameworkCore;
namespace Siyue;

public sealed record CanonicalAsset(string ObjectKey, string ContentType, string Sha256);
public sealed record CanonicalPayload(int SchemaVersion, string[] Blocks, Dictionary<string, CanonicalAsset> Assets,
    string ContextDocxKey, string ContextDocxSha256);
public sealed record LibraryOccurrence(Guid Id, int Order, string Label, string CanonicalId, int RangeStart, int RangeEnd,
    string BlocksSha256, string SourceJson, bool Replaceable, string[] Reasons,string Subject="",string Stage="",string Grade="",string[]? Tags=null);
public sealed class LibraryMaterialHead {
    public Guid MaterialId { get; set; } public Guid CourseId { get; set; }
    public Guid? CurrentEditionId { get; set; } public int Revision { get; set; }
}
public sealed class LibraryEdition {
    public Guid Id { get; set; } = Guid.NewGuid(); public Guid MaterialId { get; set; } public int Number { get; set; }
    public Guid? ParentEditionId { get; set; } public Guid ActorStaffId { get; set; } public string ActorName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = Clock.Now; public Guid RequestId { get; set; }
    public string RequestHash { get; set; } = ""; public string Title { get; set; } = "";
    public string OriginalKey { get; set; } = ""; public string OriginalSha256 { get; set; } = "";
    public string DocxKey { get; set; } = ""; public string DocxSha256 { get; set; } = "";
    public string PdfKey { get; set; } = ""; public string PdfSha256 { get; set; } = "";
    public string OccurrencesJson { get; set; } = "[]";
}
public sealed class LibraryCanonicalQuestion {
    public string Id { get; set; } = ""; public string PayloadKey { get; set; } = ""; public string PayloadSha256 { get; set; } = "";
    public string Text { get; set; } = ""; public string Subject { get; set; } = ""; public string Stage { get; set; } = "";
    public string Grade { get; set; } = ""; public string TagsJson { get; set; } = "[]";
    public string ReviewState { get; set; } = "pending"; public string EvidenceJson { get; set; } = "{}";
    public int ReviewRevision { get; set; } public Guid? ReviewedBy { get; set; } public DateTimeOffset? ReviewedAt { get; set; }
    public string ReviewEvidenceJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = Clock.Now;
}

// This context shares the application connection. It deliberately has no historical Question/Handout tables.
public sealed class LibraryEditDb(DbContextOptions<LibraryEditDb> options) : DbContext(options) {
    public DbSet<LibraryMaterialHead> Heads => Set<LibraryMaterialHead>();
    public DbSet<LibraryEdition> Editions => Set<LibraryEdition>();
    public DbSet<LibraryCanonicalQuestion> Canonicals => Set<LibraryCanonicalQuestion>();
    public DbSet<Audit> Audits => Set<Audit>();
    protected override void OnModelCreating(ModelBuilder b) {
        b.Entity<Course>().ToTable("Courses", t => t.ExcludeFromMigrations());
        b.Entity<Audit>().ToTable("Audits", t => t.ExcludeFromMigrations());
        b.Entity<LibraryMaterialHead>().ToTable("LibraryMaterialHeads");
        b.Entity<LibraryMaterialHead>().HasKey(x => x.MaterialId);
        b.Entity<LibraryMaterialHead>().Property(x => x.Revision).IsConcurrencyToken();
        b.Entity<LibraryMaterialHead>().HasOne<Course>().WithMany().HasForeignKey(x => x.CourseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<LibraryMaterialHead>().HasOne<LibraryEdition>().WithMany().HasForeignKey(x => x.CurrentEditionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<LibraryEdition>().ToTable("LibraryEditions");
        b.Entity<LibraryEdition>().HasOne<LibraryMaterialHead>().WithMany().HasForeignKey(x => x.MaterialId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<LibraryEdition>().HasIndex(x => new { x.MaterialId, x.Number }).IsUnique();
        b.Entity<LibraryEdition>().HasIndex(x => new { x.MaterialId, x.RequestId }).IsUnique();
        b.Entity<LibraryCanonicalQuestion>().ToTable("LibraryCanonicalQuestions");
        b.Entity<LibraryCanonicalQuestion>().HasKey(x => x.Id);
        b.Entity<LibraryCanonicalQuestion>().Property(x=>x.ReviewRevision).IsConcurrencyToken();
        b.Entity<LibraryCanonicalQuestion>().HasIndex(x => new { x.Subject, x.Stage, x.ReviewState });
        foreach (var p in b.Model.GetEntityTypes().SelectMany(x => x.GetProperties()).Where(x => x.ClrType == typeof(DateTimeOffset)))
            p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset,long>(v => v.UtcTicks, v => new DateTimeOffset(v,TimeSpan.Zero)));
        foreach (var p in b.Model.GetEntityTypes().SelectMany(x => x.GetProperties()).Where(x => x.ClrType == typeof(DateTimeOffset?)))
            p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset?,long?>(v => v.HasValue?v.Value.UtcTicks:null, v => v.HasValue?new DateTimeOffset(v.Value,TimeSpan.Zero):null));
    }
    public override Task<int> SaveChangesAsync(CancellationToken ct = default) {
        Guard.That(!ChangeTracker.Entries().Any(e => e.Entity is LibraryEdition or LibraryCanonicalQuestion && e.State is EntityState.Modified or EntityState.Deleted), "已保存的教材版本和规范题内容不可改写", 409);
        return base.SaveChangesAsync(ct);
    }
}

public static class LibraryQuestionQuality {
    static readonly HashSet<string> UnsafeCodes = ["pdf-orphan-prefix", "pdf-multiple-labels", "pdf-merged-region", "pdf-number-gap", "pdf-duplicate-number", "pdf-page-review", "pdf-unassigned", "unclassified", "missing-number", "duplicate-label"];
    public static (bool IsQuestion, bool Replaceable, string[] Reasons) Assess(string family, string label, IEnumerable<Issue> issues, bool rangeVerified) {
        if (family is "pdf-orphan" or "pdf-review" or "unclassified" or "reference" || string.IsNullOrWhiteSpace(label) || label.Contains("待核对") || label.Contains("待定"))
            return (false, false, ["正文、参考页或未归属内容不计作独立题目"]);
        var reasons = issues.Where(x => UnsafeCodes.Contains(x.Code) || x.Blocking && x.Code != "pdf-source-review").Select(x => x.Message).Distinct().ToList();
        if (!rangeVerified) reasons.Add("题目正文范围尚未逐块验证");
        return (true, reasons.Count == 0, reasons.ToArray());
    }
}
