using System.Text;
namespace Siyue;

// Shelf presentation only: individual source IDs, object keys and access checks never change.
public static class LibraryShelfFormats
{
    public sealed record Entry(string Id,string File,string Scope,string[] OriginPaths);
    public sealed record FormatGroup(string Primary,string[] Members);
    static readonly HashSet<string> Editable=new(StringComparer.Ordinal){".wsd",".docx",".doc"};
    public static string Extension(string file)=>Path.GetExtension(file.Replace('\\','/')).ToLowerInvariant();
    public static string Format(string file)=>Extension(file).TrimStart('.').ToUpperInvariant();
    static string Key(string value)=>value.Normalize(NormalizationForm.FormC).ToUpperInvariant();
    static string Stem(string path)=>Key(Path.GetFileNameWithoutExtension(path.Replace('\\','/')));
    static string? OriginStem(string file,string source)
    {
        var path=source.Replace('\\','/').Trim();
        var segments=path.Split('/');
        if(segments.Length<2 || segments.Any(s=>s is "" or "." or "..") ||
            Extension(file)!=Extension(path) || Stem(file)!=Stem(path)) return null;
        return Key(path[..^Extension(path).Length]);
    }

    // A pair needs the same basename AND same original source folder in the same scope.
    // When a file has multiple plausible counterpart IDs, do not pick one by heuristic.
    public static FormatGroup[] Group(IEnumerable<Entry> entries)
    {
        var rows=entries.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        var links=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        var buckets=rows.Values.Where(e=>e.Scope.Length>0 && (Extension(e.File)==".pdf"||Editable.Contains(Extension(e.File))))
            .SelectMany(e=>e.OriginPaths.Select(p=>OriginStem(e.File,p)).OfType<string>().Distinct().Select(path=>(e,path)))
            .GroupBy(x=>(x.e.Scope,x.path));
        foreach(var bucket in buckets) {
            var formats=bucket.Select(x=>x.e).DistinctBy(e=>e.Id).ToArray();
            foreach(var pdf in formats.Where(e=>Extension(e.File)==".pdf"))
                foreach(var edit in formats.Where(e=>Editable.Contains(Extension(e.File)))) {
                    if(!links.TryGetValue(pdf.Id,out var p)) links[pdf.Id]=p=new(StringComparer.Ordinal);
                    if(!links.TryGetValue(edit.Id,out var w)) links[edit.Id]=w=new(StringComparer.Ordinal);
                    p.Add(edit.Id);w.Add(pdf.Id);
                }
        }
        var pairIds=new HashSet<string>(StringComparer.Ordinal);
        var groups=new List<FormatGroup>();
        foreach(var e in rows.Values.Where(e=>Extension(e.File)==".pdf")) {
            if(!links.TryGetValue(e.Id,out var set)||set.Count!=1) continue;
            var other=set.Single();
            if(links[other].Count!=1) continue;
            pairIds.Add(e.Id);pairIds.Add(other);
            groups.Add(new(e.Id,[e.Id,other]));
        }
        groups.AddRange(rows.Values.Where(e=>!pairIds.Contains(e.Id)).Select(e=>new FormatGroup(e.Id,[e.Id])));
        return groups.ToArray();
    }
}
