namespace Siyue;

/* 地区维度（2026-12-13）
   背景：原稿库里每本书都带 Region（济南 34 / 广州 19 / 西安 45 / 苏州 7），
   但老的 36 个课位只按「年级-季节-班型」匹配，同一个课位抓到哪个城市的书就用哪个，
   于是济南初一春季 S+ 班拿到的是广州讲义。这里把地区补进课位：

   - key 形如「济南-7-春-S」，地区只认 济南 / 广州 / 通用；
   - 通用 = 全部原稿混用，等价于老的 36 个课位（历史三段式 key 也走这条）；
   - 具体城市只保留该书地区原稿产出的讲次；没有原稿就是空大纲，交教研自编，
     不再拿别的城市顶上。
*/
public sealed partial class SeasonalHandouts
{
    /// 一本书属于哪个地区。没有登记或地区为空一律算「通用」。
    static string RegionOf(Catalog catalog, string? bookId)
    {
        if (bookId is null || !catalog.Books.TryGetValue(bookId, out var book)) return GeneralRegion;
        return book.Region switch {
            "济南" => "济南",
            "广州" => "广州",
            _ => GeneralRegion
        };
    }

    /// 四段式 key 的课位：先找同年级/季节/班型的老课位，再按地区裁讲次。
    Plan SeedRegion(string key, Catalog catalog)
    {
        var match = RegionPlanKey.Match(key);
        Guard.That(match.Success, "请选择有效的地区、年级、季节和班型", 404);
        var grade = int.Parse(match.Groups["grade"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var season = match.Groups["season"].Value;
        var tier = match.Groups["tier"].Value;
        var region = match.Groups["region"].Value;
        var seed = catalog.Plans.FirstOrDefault(p => p.Grade == grade && p.Season == season && p.Tier == tier);
        Guard.That(seed is not null, "请选择有效的地区、年级、季节和班型", 404);
        if (region == GeneralRegion) return seed! with { Key = key, Region = GeneralRegion };
        var lectures = seed!.Lectures.Where(l => RegionOf(catalog, l.BookId) == region).ToArray();
        return seed with { Key = key, Region = region, Lectures = lectures };
    }
}
