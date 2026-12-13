namespace Siyue;

/* 地区 / 班型 / 讲次命中（2026-12-13，第 3 版）

   第 2 版的问题（实测，不是推测）：一个课位只取「一本书」——同季节同班型如果有多本册子
   （上册/下册、前 N 讲/后 N 讲、不同年份），模块多的那本胜出，另一本直接丢。实测 5 组：

     广州 8 春 S+   春下 6 讲 + 春季 8 讲            → 并集 14 讲，只取了 6 讲
     济南 7 春 A    2025 下册 9 讲 + 2026 前 8 讲    → 并集 17 讲，只取了 9 讲
     济南 9 春 S    前 7 讲 + 后 7 讲 + 2026 1-8 讲   → 并集 14 讲，只取了 8 讲

   所以这一版把命中粒度从「册」降到「讲」：同一课位（地区-年级-季节-班型）内的所有册子
   按讲次号取并集，同号取最新年份，同题多版本的模块合并去重。册子的边界不再决定讲次的边界。

   三级锚点：
     路径（地区 + 年级 + 班型）—— 决定教谁、什么难度。这一层不能跨：广州 7 春 S+/S/自招
       都是第 1-8 讲，但同号同题 0 个，跨班型按号拼会串课。
     学期（季节）—— 决定这一册。寒和春各自从第 1 讲开始，所以只能同季节内并集。
     讲次（号 + 标题）—— 决定这一讲。同季节内按号对齐可信；跨季节只能按标题对齐。

   命中动作只有三档，全部留痕：
     拼接：同课位多册 → 讲次号并集；同号取最新年份；同题模块合并
     占位：讲次在库里一讲都没有 → 保留讲次占位（骨架不塌），标「待教研自编」
     借调：未启用。实测 46 个课位里借调触发 0 次——现有 105 本放开「册」这个粒度就够覆盖，
           之前那套「回退通用 / 跨城借稿」是过度设计。

   班型词表（2026-12-13 补）：推荐生 / 推荐A / 推荐B / 推荐班 / 自招 / 超A / 超B / S+ / S / A /
   双周班 / 领航班 / 勤思 / 创新 / 培优班。裸「培优」不并进 A——西安的「培优-第X讲」是一整
   条独立路径（与超A/超B 并列），并进 A 会让两条路径互相顶掉。
   「必刷 / 压题 / 二刷」是配套资料，不进课位。
*/
public sealed partial class SeasonalHandouts
{
    /// 班型下拉顺序：由高到低。培优班放在 A 之后——它是城市口径里不分层的整班。
    static readonly string[] TierOrder =
        ["S+","S","A","超A","超B","自招","推荐生","推荐A","推荐B","推荐班","双周班","领航班","勤思","创新","培优班"];

    /// 配套资料（练习册/专题课/二刷），不是课时册。
    static readonly string[] MaterialWords = ["必刷","压题","二刷"];

    /// 库里没有任何班型标注的册子，单独成这一档，不再散在没人点得到的地方。
    const string NoTierName = "不分班型";

    /// 课位视图：Summary 下发，前端据此生成下拉。
    public sealed record SlotView(string Key, int Grade, string Season, string Tier, string Region,
        int Lectures, int Modules, string? Legacy);

    /// 配套资料（必刷/压题/二刷）：是练习册不是课时册，既不进课位也不当「无班型」的填充。
    static bool IsMaterial(Book book) => MaterialWords.Any(w => (book.Title ?? "").Contains(w));

    /// 一本书的班型：先排除配套资料，再按书名里的说法认，最后才看字段。
    /// 顺序有讲究：「推荐生」必须先于「推荐班」，「推荐A」必须先于「推荐班」；
    /// 「超A」必须先于「培优A」，否则「超A班」会被 A 吃掉。
    static string? TierOf(Book book)
    {
        var title = book.Title ?? "";
        if (MaterialWords.Any(w => title.Contains(w))) return null;
        if (title.Contains("推荐生")) return "推荐生";
        if (title.Contains("推荐A")) return "推荐A";
        if (title.Contains("推荐B")) return "推荐B";
        if (title.Contains("推荐班") || title.Contains("推荐必刷")) return "推荐班";
        if (title.Contains("自招")) return "自招";
        if (title.Contains("超常A")) return "超A";
        if (title.Contains("超常B")) return "超B";
        if (title.Contains("超A")) return "超A";
        if (title.Contains("超B")) return "超B";
        if (title.Contains("领航")) return "领航班";
        if (title.Contains("勤思")) return "勤思";
        if (title.Contains("创新")) return "创新";
        if (title.Contains("双周")) return "双周班";
        if (title.Contains("S+")) return "S+";
        if (title.Contains("培优S") || title.Contains("S班")) return "S";
        if (title.Contains("培优A") || title.Contains("A班")) return "A";
        if (title.Contains("培优")) return "培优班";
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

    /// 讲次标题归一：去括号、去「第X讲」、去空白标点。只用来判断「同一讲」。
    static string TopicKey(string? title)
    {
        var s = title ?? "";
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[（(].*?[)）]", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"第[一二三四五六七八九十百\d]+讲[：:、\s-]*", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[\s\-—_·、,，。:：+＋]", "");
        return s;
    }

    /// 命中核心：同课位内所有册子按讲次号取并集。
    /// 同号取年份最新的一本；标题同题的多个版本模块合并去重；标题不同的不合并，只在来源里注明。
    (Lecture[] Lectures, Book? Source) MergeByLecture(Catalog catalog, Book[] books)
    {
        var cells = books
            .Select(b => (Book: b, Lectures: LecturesOf(catalog, b)))
            .Where(x => x.Lectures.Length > 0)
            .SelectMany(x => x.Lectures.Select(l => (x.Book, Lecture: l)))
            .GroupBy(x => x.Lecture.No)
            .OrderBy(g => g.Key);

        var list = new List<Lecture>();
        var coverage = new Dictionary<Book, int>();
        foreach (var cell in cells) {
            var ranked = cell
                .OrderByDescending(x => x.Book.Year)
                .ThenByDescending(x => x.Lecture.Modules.Length)
                .ToArray();
            var head = ranked[0];
            var key = TopicKey(head.Lecture.Title);
            var sameTopic = ranked.Where(x => TopicKey(x.Lecture.Title) == key).ToArray();
            var modules = sameTopic
                .SelectMany(x => x.Lecture.Modules)
                .Where(m => !string.IsNullOrWhiteSpace(m.Title))
                .GroupBy(m => m.Title.Trim())
                .Select(g => g.First())
                .ToArray();
            var origin = head.Lecture.Origin;
            if (sameTopic.Length > 1)
                origin += "（" + string.Join("/", sameTopic.Select(x => (x.Book.Year > 0 ? x.Book.Year + "年" : "旧版")).Distinct()) + "两版模块合并）";
            list.Add(head.Lecture with { Modules = modules, Origin = origin });
            coverage[head.Book] = coverage.GetValueOrDefault(head.Book) + 1;
        }
        var source = coverage.Count == 0 ? null
            : coverage.OrderByDescending(kv => kv.Value).ThenByDescending(kv => kv.Key.Year).First().Key;
        return (list.OrderBy(l => l.No).ToArray(), source);
    }

    Book[] BooksIn(Catalog catalog, string region, int grade, string season) =>
        catalog.Books.Values
            .Where(b => b.Region == region && b.Grade == grade && b.Season == season && (b.Lectures?.Length ?? 0) > 0)
            .ToArray();

    /// 四段式 key 的课位：本地区同学期同班型的书全部参与拼接；没有同班型的书才退到「不分班型」。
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
        var neutral = books.Where(b => !IsMaterial(b) && TierOf(b) is null).ToArray();
        var pool = exact.Length > 0 ? exact : neutral;
        if (pool.Length == 0)
            return new Plan(key, grade, season, tier, [], seed?.EditionId, region, Fallback: true);

        var (lectures, source) = MergeByLecture(catalog, pool);
        if (lectures.Length == 0 || ModuleCount(lectures) == 0)
            return new Plan(key, grade, season, tier, [], seed?.EditionId, region, Fallback: true);

        return new Plan(key, grade, season, tier, lectures, seed?.EditionId, region,
            Fallback: exact.Length == 0 && tier != NoTierName, SourceBook: source?.Id, SourceTitle: source?.Title);
    }

    /// Summary 下发的课位：通用 36 个（历史）+ 各城市库里实际有内容的班型，带讲次数与模块数，
    /// 前端直接显示「这套课位有几讲」，不用先点开才知道是不是空的。
    SlotView[] RegionalSlots(Catalog catalog)
    {
        var slots = new List<SlotView>();
        foreach (var region in Regions.Where(r => r != GeneralRegion)) {
            var books = catalog.Books.Values
                .Where(b => b.Region == region && (b.Lectures?.Length ?? 0) > 0)
                .ToArray();
            foreach (var group in books.GroupBy(b => (b.Grade, b.Season, Tier: TierOf(b))).Where(g => g.Key.Tier is not null)) {
                var (lectures, _) = MergeByLecture(catalog, group.ToArray());
                var modules = ModuleCount(lectures);
                if (lectures.Length == 0 || modules == 0) continue;
                slots.Add(new SlotView($"{region}-{group.Key.Grade}-{group.Key.Season}-{group.Key.Tier}",
                    group.Key.Grade, group.Key.Season, group.Key.Tier!, region, lectures.Length, modules, null));
            }
            // 没有班型标注的书单独成「通用」档，避免这批内容谁都点不到
            var neutral = books.GroupBy(b => (b.Grade, b.Season)).ToArray();
            foreach (var g in neutral) {
                var free = g.Where(b => !IsMaterial(b) && TierOf(b) is null).ToArray();
                if (free.Length == 0) continue;
                var (lectures, _) = MergeByLecture(catalog, free);
                var modules = ModuleCount(lectures);
                if (lectures.Length == 0 || modules == 0) continue;
                slots.Add(new SlotView($"{region}-{g.Key.Grade}-{g.Key.Season}-{NoTierName}",
                    g.Key.Grade, g.Key.Season, NoTierName, region, lectures.Length, modules, null));
            }
        }
        foreach (var plan in catalog.Plans)
            slots.Add(new SlotView(GeneralRegion + "-" + plan.Key, plan.Grade, plan.Season, plan.Tier,
                GeneralRegion, plan.Lectures.Length, ModuleCount(plan.Lectures), plan.Key));
        return slots
            .GroupBy(s => s.Key).Select(g => g.OrderByDescending(s => s.Lectures).First())
            .OrderBy(s => Array.IndexOf(Regions, s.Region))
            .ThenBy(s => s.Grade)
            .ThenBy(s => "春夏暑秋".IndexOf(s.Season))
            .ThenBy(s => Array.IndexOf(TierOrder, s.Tier) is var i && i >= 0 ? i : 99)
            .ToArray();
    }
}
