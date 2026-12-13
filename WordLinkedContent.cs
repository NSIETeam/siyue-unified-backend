using System.IO.Compression;
using System.Xml.Linq;

namespace Siyue;

public partial class WordDocuments
{
    // Work only on the rendering copy. Keep the uploaded package and its source hash intact.
    public static string PrepareWordCopy(string input, string dir)
    {
        if (!Path.GetExtension(input).Equals(".docx", StringComparison.OrdinalIgnoreCase)) return input;
        using var original = ZipFile.OpenRead(input);
        ValidateArchive(original);
        var edits = new Dictionary<string, XDocument>();
        var placeholder = $"siyue-linked-image-{Guid.NewGuid():N}.svg";
        var addPlaceholder = false;
        foreach (var entry in original.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            var rels = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
            var external = rels.Root!.Elements().Where(r =>
                string.Equals((string?)r.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)
                && !((string?)r.Attribute("Type") ?? "").EndsWith("/hyperlink", StringComparison.Ordinal)).ToArray();
            if (external.Length == 0) continue;
            var owner = entry.FullName == "_rels/.rels" ? "" :
                ("/" + entry.FullName[..^5]).Replace("/_rels/", "/").TrimStart('/');
            XDocument? part = null;
            if ((owner.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || owner.EndsWith(".vml", StringComparison.OrdinalIgnoreCase))
                && original.GetEntry(owner) is { } ownerEntry)
            {
                using var content = ownerEntry.Open();
                part = XDocument.Load(content, LoadOptions.PreserveWhitespace);
                edits[owner] = part;
            }
            var embeddedImages = rels.Root.Elements().Where(r => !string.Equals((string?)r.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)
                && ((string?)r.Attribute("Type"))?.EndsWith("/image", StringComparison.Ordinal) == true
                && Uri.TryCreate(new Uri("https://package.invalid/" + owner), (string?)r.Attribute("Target"), out var target)
                && target.Host == "package.invalid" && original.GetEntry(Uri.UnescapeDataString(target.AbsolutePath.TrimStart('/'))) != null)
                .Select(r => (string?)r.Attribute("Id")).ToHashSet();
            var refs = part?.Descendants().Attributes().Where(a => a.Name.Namespace == R
                || a.Name.NamespaceName == "http://purl.oclc.org/ooxml/officeDocument/relationships"
                || a.Name == XName.Get("relid", "urn:schemas-microsoft-com:office:office")).ToLookup(a => a.Value);
            foreach (var rel in external)
            {
                var id = (string)rel.Attribute("Id")!;
                var isImage = ((string?)rel.Attribute("Type"))?.EndsWith("/image", StringComparison.Ordinal) == true;
                var usePlaceholder = false;
                foreach (var attr in refs?[id] ?? [])
                {
                    var node = attr.Parent!;
                    if (isImage)
                    {
                        if (node.Name.LocalName == "imagedata") node.Attribute("src")?.Remove();
                        if (attr.Name.LocalName == "link")
                        {
                            var embed = attr.Name.Namespace + "embed";
                            attr.Remove();
                            if (node.Attribute(embed) is { } cache && embeddedImages.Contains(cache.Value)) continue;
                            node.SetAttributeValue(embed, id);
                        }
                        usePlaceholder = true;
                    }
                    else if (node.Name.LocalName == "OLEObject")
                    {
                        var container = node.Ancestors(W + "object").FirstOrDefault();
                        if (container != null && !ImageNodes(container).Any())
                            container.AddBeforeSelf(new XElement(W + "t", "〔外部对象未随文档保存〕"));
                        node.Remove();
                    }
                    else if (node.Name == W + "altChunk")
                        node.ReplaceWith(new XElement(W + "p", new XElement(W + "r", new XElement(W + "t", "〔外部内容未随文档保存〕"))));
                    else attr.Remove();
                }
                if (usePlaceholder)
                {
                    rel.SetAttributeValue("Target", "/" + placeholder);
                    rel.Attribute("TargetMode")!.Remove();
                    addPlaceholder = true;
                }
                else rel.Remove();
            }
            edits[entry.FullName] = rels;
        }
        if (edits.Count == 0) return input;
        if (addPlaceholder)
        {
            using var types = original.GetEntry("[Content_Types].xml")!.Open();
            var manifest = XDocument.Load(types, LoadOptions.PreserveWhitespace);
            manifest.Root!.Add(new XElement(manifest.Root.Name.Namespace + "Override",
                new XAttribute("PartName", "/" + placeholder), new XAttribute("ContentType", "image/svg+xml")));
            edits["[Content_Types].xml"] = manifest;
            XNamespace svg = "http://www.w3.org/2000/svg";
            edits[placeholder] = new XDocument(new XElement(svg + "svg", new XAttribute("width", 240), new XAttribute("height", 48),
                new XElement(svg + "rect", new XAttribute("width", 240), new XAttribute("height", 48), new XAttribute("fill", "#eeeeee")),
                new XElement(svg + "text", new XAttribute("x", 10), new XAttribute("y", 30), new XAttribute("font-size", 18), "外部图片未随文档保存")));
        }
        var output = Path.Combine(dir, $"render-{Guid.NewGuid():N}.docx");
        File.Copy(input, output);
        using var copy = ZipFile.Open(output, ZipArchiveMode.Update);
        foreach (var (name, xml) in edits)
        {
            copy.GetEntry(name)?.Delete();
            using var stream = copy.CreateEntry(name).Open();
            xml.Save(stream, SaveOptions.DisableFormatting);
        }
        return output;
    }
}
