namespace Siyue;

/* 地区维度（2026-12-13）

   背景：原稿库里每本书都带 Region（西安 45 / 济南 34 / 广州 19 / 苏州 7），但 36 个课位
   只按「年级-季节-班型」匹配，同一个课位抓到哪个城市的书就用哪个，于是济南初一春季
   S+ 班拿到的是广州讲义。

   一、key 形如「济南-7-春-S」。地区只认 济南 / 广州 / 通用；通用 = 老的 36 个课位，
       历史三段式 key 也走这条。
   二、地区课位不是从老课位里「切」出来的——那样会把别的城市的讲次切没，而实际上
       自己的书就在库里。这里直接按地区从原稿库组：同地区 + 同年级 + 同季节的书，
       整册书优先，只有零散单讲时才按讲次号合并。
   三、班型字段 78/105 本书是空的，班型实际写在书名里（培优A / 培优S / 推荐生 / 自招 /
       超A …），所以先认字段、再认书名，认不出来的书算「不分班型」，排在完全匹配之后、
       班型不符之前。
   四、本地区一本可用书都没有，或组出来的讲次全是空壳（0 个知识点模块）时，回退到通用
       课位并置 Fallback，前端据此提示「本地区暂无原稿，暂用通用稿」，不留白页面。
*/
public sealed partial class SeasonalHandouts
{
    /// 书上的班型：字段优先，缺了从书名认。
    static string? TierOf(Book book)
    {
        if (book.Tier is "A" or "S" or "S+") return book.Tier;
        var title = book.Title ?? "";
        if (title.Contains("推荐生") || title.Contains("自招")) return "S+";
        if (title.Contains("超A") || title.Contains("培优A") || title.Contains("A班")
            || title.Contains("（A") || title.Contains("A（")) return "A";
        if (title.Contains("培优S") || title.Contains("S+班") || title.Contains("S班")) return "S";
        return null;
    }

    static int TierRank(string? tier) => tier switch { "A" => 1, "S" => 2, "S+" => 3, _ => 0 };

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

    /// 整册书里挑一本：班型完全匹配 > 书没标班型 > 班型不符，再看模块数、年份。
    (Lecture[] Lectures, Book? Book) PickWhole(Catalog catalog, Book[] books, string tier)
    {
        var ranked = books
            .Select(b => (Book: b, Lectures: LecturesOf(catalog, b)))
            .Where(x => x.Lectures.Length > 0)
            .OrderByDescending(x => TierOf(x.Book) == tier ? 2 : TierOf(x.Book) is null ? 1 : 0)
            .ThenBy(x => Math.Abs(TierRank(tier) - TierRank(TierOf(x.Book))))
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

    /// 四段式 key 的课位：按地区从原稿库组讲次，组不出来回退通用并标注。
    Plan SeedRegion(string key, Catalog catalog)
    {
        var match = RegionPlanKey.Match(key);
        Guard.That(match.Success, "请选择有效的地区、年级、季节和班型", 404);
        var region = match.Groups["region"].Value;
        var grade = int.Parse(match.Groups["grade"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var season = match.Groups["season"].Value;
        var tier = match.Groups["tier"].Value;
        var seed = catalog.Plans.FirstOrDefault(p => p.Grade == grade && p.Season == season && p.Tier == tier);
        Guard.That(seed is not null, "请选择有效的地区、年级、季节和班型", 404);
        if (region == GeneralRegion) return seed! with { Key = key, Region = GeneralRegion };

        var books = catalog.Books.Values
            .Where(b => b.Region == region && b.Grade == grade && b.Season == season && (b.Lectures?.Length ?? 0) > 0)
            .ToArray();
        var whole = books.Where(b => b.Lectures!.Length >= 5).ToArray();
        Lecture[] lectures;
        Book? source = null;
        if (whole.Length > 0) (lectures, source) = PickWhole(catalog, whole, tier);
        else lectures = MergeSingles(catalog, books.OrderByDescending(b => b.Year).ThenBy(b => b.Id).ToArray());

        if (lectures.Length == 0 || ModuleCount(lectures) == 0)
            return seed! with { Key = key, Region = region, Fallback = true };

        return new Plan(key, grade, season, tier, lectures, seed!.EditionId, region,
            Fallback: false, SourceBook: source?.Id, SourceTitle: source?.Title);
    }
}
