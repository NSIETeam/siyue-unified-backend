namespace Siyue;

/* 地区 / 班型维度（2026-12-13，第 2 版）

   背景一：原稿库里每本书带 Region（西安 45 / 济南 34 / 广州 19 / 苏州 7）与班型，但 36 个
   课位只按「年级-季节-班型」匹配，同一课位抓到哪个城市的书就用哪个，于是济南初一春季
   推荐生班拿到广州讲义。

   背景二（2026-12-13 教研确认）：推荐生、自招、超A 不是 S+ 的别名，是各自独立的班型；
   教师版讲义也不等于学生版，必须分开成册。所以班型不能只有 A/S/S+ 三档。

   一、班型只认这几个值：S+ / S / A / 超A / 自招 / 推荐生 / 双周班 / 领航班。
       书名里带「必刷 / 压题 / 二刷」的是配套资料，不是课时册，不参与班型。
       字段 Tier 只作兜底，主要从书名认（105 本里 78 本 Tier 是空的）。
   二、key 形如「济南-7-春-推荐生」。地区只认 济南 / 广州 / 通用；通用 = 老的 36 个课位，
       历史三段式 key 也走这条。
   三、地区的可选班型由原稿库现状生成（Summary 下发），库里没有的班型不下发，
       前端就不会选到一个空课位。
   四、地区课位直接从书组讲次（不从通用课位里切）：同地区 + 同年级 + 同季节，班型完全
       匹配的书优先，其次是不分班型的书；整册书（≥5 讲）优先，只有零散单讲时才按讲次号
       合并。组不出带模块的讲次时留空并置 Fallback，前端提示交教研自编。
*/
public sealed partial class SeasonalHandouts
{
    /// 下拉顺序：由高到低，S+ 在最前。
    static readonly string[] TierOrder = ["S+","S","A","超A","自招","推荐生","双周班","领航班"];

    /// 配套资料（练习册/专题课/二刷），不是课时册。
    static readonly string[] MaterialWords = ["必刷","压题","二刷"];

    /// 课位视图：Summary 下发，前端据此生成三个下拉。
    public sealed record SlotView(string Key, int Grade, string Season, string Tier, string Region, string? Legacy);

    /// 一本书的班型：先排除配套资料，再按书名里的说法认，最后才看字段。
    static string? TierOf(Book book)
    {
        var title = book.Title ?? "";
        if (MaterialWords.Any(w => title.Contains(w))) return null;
        if (title.Contains("推荐生")) return "推荐生";
        if (title.Contains("自招")) return "自招";
        if (title.Contains("超A")) return "超A";
        if (title.Contains("领航")) return "领航班";
        if (title.Contains("双周")) return "双周班";
        if (title.Contains("S+")) return "S+";
        if (title.Contains("培优S") || title.Contains("S班")) return "S";
        if (title.Contains("培优A") || title.Contains("A班")) return "A";
        return book.Tier is "A" or "S" or "S+" ? book.Tier : null;
    }

    /// 一本书的讲次：标题与印刷页来自书，知识点模块按「书 + 讲次号」挂回去。
    Lecture[] LecturesOf(Catalog catalog, Book book) =>
        (book.Lectures ?? [])
            .Where(l => l.No is > 0 and <= 99 && !string.IsNullOrWhiteSpace(l.Title))
            .OrderBy(l => l.No)
            .Select(l => new Lecture(l.No, l.Title.Trim(),
                $"【{book.Region}】{book.Title} · 第{l.Page}页", "handout", book.Id,
                catalog.Modules.Values
                    .Where(m => m.BookId == book.Id && m.No == l.No)
                    .Select(m => new OutlineModule(m.Title, "", m.Id))
                    .ToArray()))
            .ToArray();

    static int ModuleCount(Lecture[] lectures) => lectures.Sum(l => l.Modules.Length);

    /// 整册书优先：讲次多、模块全的那本最像「这本册子」。
    (Lecture[] Lectures, Book? Book) PickWhole(Catalog catalog, Book[] books)
    {
        var ranked = books
            .Select(b => (Book: b, Lectures: LecturesOf(catalog, b)))
            .Where(x => x.Lectures.Length > 0)
            .OrderByDescending(x => x.Lectures.Length >= 5)
            .ThenByDescending(x => ModuleCount(x.Lectures))
            .ThenByDescending(x => x.Book.Year)
            .FirstOrDefault();
        return ranked.Book is null ? ([], null) : (ranked.Lectures, ranked.Book);
    }

    /// 只有零散单讲书时按讲次号合并：同一讲取最新一本，最多 40 讲。
    Lecture[] MergeSingles(Catalog catalog, Book[] books)
    {
        var seen = new HashSet<int>();
        var list = new List<Lecture>();
        foreach (var book in books) {
            foreach (var lecture in LecturesOf(catalog, book)) {
                if (seen.Add(lecture.No)) list.Add(lecture);
                if (list.Count >= 40) break;
            }
            if (list.Count >= 40) break;
        }
        return list.OrderBy(l => l.No).ToArray();
    }

    Book[] BooksIn(Catalog catalog, string region, int grade, string season) =>
        catalog.Books.Values
            .Where(b => b.Region == region && b.Grade == grade && b.Season == season && (b.Lectures?.Length ?? 0) > 0)
            .ToArray();

    /// 四段式 key 的课位：先取本地区同学期且班型匹配的书，再退到不分班型的书。
    Plan SeedRegion(string key, Catalog catalog)
    {
        var match = RegionPlanKey.Match(key);
        Guard.That(match.Success, "请选择有效的地区、年级、季节和班型", 404);
        var region = match.Groups["region"].Value;
        var grade = int.Parse(match.Groups["grade"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var season = match.Groups["season"].Value;
        var tier = match.Groups["tier"].Value;
        var seed = catalog.Plans.FirstOrDefault(p => p.Grade == grade && p.Season == season && p.Tier == tier);
        if (region == GeneralRegion) {
            Guard.That(seed is not null, "请选择有效的地区、年级、季节和班型", 404);
            return seed! with { Key = key, Region = GeneralRegion };
        }

        var books = BooksIn(catalog, region, grade, season);
        var exact = books.Where(b => TierOf(b) == tier).ToArray();
        var neutral = books.Where(b => TierOf(b) is null).ToArray();
        var pool = exact.Length > 0 ? exact : neutral;
        if (pool.Length == 0)
            return new Plan(key, grade, season, tier, [], seed?.EditionId, region, Fallback: true);

        var whole = pool.Where(b => b.Lectures!.Length >= 5).OrderByDescending(b => b.Year).ToArray();
        Lecture[] lectures;
        Book? source = null;
        if (whole.Length > 0) (lectures, source) = PickWhole(catalog, whole);
        else lectures = MergeSingles(catalog, pool.OrderByDescending(b => b.Year).ThenBy(b => b.Id).ToArray());

        if (lectures.Length == 0 || ModuleCount(lectures) == 0)
            return new Plan(key, grade, season, tier, [], seed?.EditionId, region, Fallback: true);

        return new Plan(key, grade, season, tier, lectures, seed?.EditionId, region,
            Fallback: exact.Length == 0, SourceBook: source?.Id, SourceTitle: source?.Title);
    }

    /// Summary 下发的课位：通用 36 个（历史）+ 各城市库里实际有册子的班型。
    SlotView[] RegionalSlots(Catalog catalog)
    {
        var slots = new List<SlotView>();
        foreach (var region in Regions.Where(r => r != GeneralRegion))
            foreach (var group in catalog.Books.Values
                .Where(b => b.Region == region && (b.Lectures?.Length ?? 0) > 0)
                .GroupBy(b => (b.Grade, b.Season, Tier: TierOf(b)))
                .Where(g => g.Key.Tier is not null)
                .Where(g => g.Any(b => ModuleCount(LecturesOf(catalog, b)) > 0))) {
                var tier = group.Key.Tier!;
                slots.Add(new SlotView($"{region}-{group.Key.Grade}-{group.Key.Season}-{tier}",
                    group.Key.Grade, group.Key.Season, tier, region, null));
            }
        foreach (var plan in catalog.Plans)
            slots.Add(new SlotView(GeneralRegion + "-" + plan.Key, plan.Grade, plan.Season, plan.Tier, GeneralRegion, plan.Key));
        return slots
            .GroupBy(s => s.Key).Select(g => g.First())
            .OrderBy(s => Array.IndexOf(Regions, s.Region))
            .ThenBy(s => s.Grade)
            .ThenBy(s => "春夏暑秋".IndexOf(s.Season))
            .ThenBy(s => Array.IndexOf(TierOrder, s.Tier))
            .ToArray();
    }
}
