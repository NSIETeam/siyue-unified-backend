using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Siyue;

/// <summary>Creates an immutable export copy. Never changes the canonical question or source DOCX.</summary>
public static class LibraryDocumentRenderer
{
    public sealed record AssetInput(byte[] Bytes, string ContentType, string Sha256);
    public sealed record RenderResult(string SourceSha256, string OutputSha256, int OriginalBlockCount,
        int OutputBlockCount, int RangeStart, int RangeEnd, int ReplacementBlockCount,
        string OriginalBlocksSha256, string ReplacementBlocksSha256, bool UnselectedBlocksPreserved,
        IReadOnlyDictionary<string, string> RelationshipMap);

    static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly XNamespace PR = "http://schemas.openxmlformats.org/package/2006/relationships";
    static readonly XNamespace CT = "http://schemas.openxmlformats.org/package/2006/content-types";
    static readonly XNamespace WP = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    static readonly Regex ShaPattern = new("^[0-9a-fA-F]{64}$");
    static readonly Regex LabelPrefix = new(@"^\s*(?<label>[【\[]?\s*(?:例(?:题)?|练(?:习|习题)?|测(?:试题|试)?|习题|题)\s*[0-9０-９一二三四五六七八九十百]+(?:\s*[-－﹣—]\s*[0-9０-９]+)*\s*[】\]]?\s*[.．、:：]?|第\s*[0-9０-９一二三四五六七八九十百]+\s*题[.．、:：]?|[【\[]\s*[0-9０-９]{1,3}\s*[】\]]|[0-9０-９]{1,3}\s*[.．、](?![0-9０-９]))\s*");
    static readonly Dictionary<string, string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ["image/png"]="png", ["image/jpeg"]="jpg", ["image/gif"]="gif", ["image/bmp"]="bmp",
        ["image/tiff"]="tif", ["image/x-emf"]="emf", ["image/emf"]="emf",
        ["image/x-wmf"]="wmf", ["image/wmf"]="wmf", ["image/svg+xml"]="svg"
    };

    public static string BlocksSha256(IEnumerable<string> xml) => HashElements(xml.Select(ParseElement));

    public static RenderResult Render(string sourceDocx, string targetDocx, int rangeStart, int rangeEnd,
        string expectedOriginalBlocksSha256, IReadOnlyList<string> replacementXml,
        IReadOnlyDictionary<string, AssetInput> assets, string displayLabel, string? replacementSourceDocx = null)
    {
        Require(!string.Equals(Path.GetFullPath(sourceDocx), Path.GetFullPath(targetDocx), StringComparison.OrdinalIgnoreCase), "Source and output must differ");
        Require(!File.Exists(targetDocx), "Output already exists; use a new edition path");
        Require(ShaPattern.IsMatch(expectedOriginalBlocksSha256 ?? ""), "Expected block hash is required");
        Require(!string.IsNullOrWhiteSpace(displayLabel) && displayLabel.Length <= 100 && !displayLabel.Any(char.IsControl), "Invalid display label");
        Require(replacementXml.Count is > 0 and <= 2000, "Replacement must contain complete blocks");
        WordDocuments.CheckPackage(sourceDocx);
        var sourceHash = FileHash(sourceDocx);
        var original = ReadPackage(sourceDocx);
        var output = new Dictionary<string, byte[]>(original, StringComparer.Ordinal);
        var document = ParseDocument(Required(original, "word/document.xml"));
        var body = document.Root?.Element(W + "body") ?? throw Fail("DOCX body missing");
        var nodes = FlatNodes(body).ToArray();
        Require(rangeStart >= 0 && rangeEnd > rangeStart && rangeEnd <= nodes.Length, "Block range is invalid");
        var before = nodes.Select(x => HashElements([x])).ToArray();
        var selected = nodes[rangeStart..rangeEnd];
        var selectedHash = HashElements(selected);
        Require(selectedHash.Equals(expectedOriginalBlocksSha256, StringComparison.OrdinalIgnoreCase), "Original block range hash mismatch");
        Require(selected.All(x => x.Parent == selected[0].Parent), "Range crosses content-control boundaries");
        Require(selected[0].Parent is XElement parent && (parent.Name == W + "body" || parent.Name == W + "sdtContent"), "Partial table or unsupported container range");
        Require(!selected.Any(x => x.DescendantsAndSelf(W + "sectPr").Any()), "Selected range contains a section boundary");
        Require(!selected.SelectMany(x => x.Descendants()).Any(x => x.Name.Namespace == W && x.Name.LocalName is "bookmarkStart" or "bookmarkEnd" or "commentRangeStart" or "commentRangeEnd" or "footnoteReference" or "endnoteReference"), "Selected range has cross-part or bookmark references");
        foreach (var sdt in selected.SelectMany(x => x.Ancestors(W + "sdt")).Distinct())
            Require(!sdt.Descendants(W + "sdtPr").Elements().Any(x => x.Name == W + "dataBinding" || x.Name == W + "lock"), "Bound or locked content controls are unsupported");
        var sectionBefore = HashElements(body.Elements(W + "sectPr"));
        Require(body.Elements(W + "sectPr").Count() <= 1 && (!body.Elements(W + "sectPr").Any() || body.Elements().Last().Name == W + "sectPr"), "Invalid terminal section properties");

        var replacement = replacementXml.Select(ParseElement).ToList();
        foreach (var block in replacement) {
            Require(block.Name == W + "p" || block.Name == W + "tbl", "Replacement blocks must be complete paragraphs or whole tables");
            Require(!block.DescendantsAndSelf(W + "sectPr").Any(), "Replacement cannot introduce section boundaries");
            Require(!block.Descendants().Any(x => x.Name.Namespace == W && new[] { "altChunk", "subDoc", "footnoteReference", "endnoteReference", "commentReference", "commentRangeStart", "commentRangeEnd", "bookmarkStart", "bookmarkEnd", "instrText", "fldSimple", "sdt" }.Contains(x.Name.LocalName)), "Replacement contains unsupported cross-part, field, bookmark, or content-control dependencies");
        }
        // A heading rendered into source pixels cannot safely be rewritten as text.
        // Show the occurrence label separately, keeping the original raster intact.
        ApplyLabel(replacement, displayLabel);
        Dictionary<string, byte[]>? context = null;
        if (replacementSourceDocx != null) {
            WordDocuments.CheckPackage(replacementSourceDocx);
            context = ReadPackage(replacementSourceDocx);
        }
        ImportFormatting(original, output, context, replacement);

        var rels = original.TryGetValue("word/_rels/document.xml.rels", out var relBytes)
            ? ParseDocument(relBytes) : new XDocument(new XElement(PR + "Relationships"));
        Require(rels.Root?.Name == PR + "Relationships", "Invalid document relationships");
        var relIds = rels.Root!.Elements().Select(x => (string?)x.Attribute("Id") ?? "").ToHashSet(StringComparer.Ordinal);
        Require(relIds.Count == rels.Root.Elements().Count(), "Duplicate relationship identifiers");
        var types = ParseDocument(Required(original, "[Content_Types].xml"));
        var relationshipMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var refs = replacement.SelectMany(x => x.DescendantsAndSelf().Attributes()).Where(a => a.Name.Namespace == R).ToArray();
        Require(refs.All(a => a.Name.LocalName == "embed" && (a.Parent!.Name == A + "blip" || a.Parent.Name.LocalName == "svgBlip") ||
            a.Name.LocalName == "id" && a.Parent!.Name == V + "imagedata"), "Replacement contains unsupported non-image relationships");
        foreach (var group in refs.GroupBy(x => x.Value, StringComparer.Ordinal)) {
            var oldId = group.Key;
            Require(group.All(a => a.Name.LocalName is "embed" or "id"), "External image links are unsupported");
            Require(assets.TryGetValue(oldId, out var asset), "Replacement image asset missing: " + oldId);
            Require(asset!.Bytes.Length > 0 && asset.Bytes.Length <= 32 * 1024 * 1024 && ShaPattern.IsMatch(asset.Sha256), "Invalid image asset");
            var hash = BytesHash(asset.Bytes);
            Require(hash.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase), "Replacement asset hash mismatch");
            Require(ImageExtensions.TryGetValue(asset.ContentType, out var extension), "Unsupported replacement asset content type");
            if (context != null) VerifyContextAsset(context, oldId, hash);
            var same = rels.Root.Elements().FirstOrDefault(x => ((string?)x.Attribute("Type"))?.EndsWith("/image", StringComparison.Ordinal) == true &&
                (string?)x.Attribute("TargetMode") != "External" && output.TryGetValue(ResolvePart((string?)x.Attribute("Target") ?? ""), out var data) && BytesHash(data) == hash);
            string newId;
            if (same != null) newId = (string)same.Attribute("Id")!;
            else {
                var part = "word/media/library-" + hash + "." + extension;
                Require(!output.TryGetValue(part, out var old) || BytesHash(old) == hash, "Image part collision");
                output[part] = asset.Bytes.ToArray();
                var number = 1;
                do { newId = "rIdLibrary" + number++; } while (!relIds.Add(newId));
                rels.Root.Add(new XElement(PR + "Relationship", new XAttribute("Id", newId),
                    new XAttribute("Type", R.NamespaceName + "/image"), new XAttribute("Target", part[5..])));
                EnsureType(types, part, asset.ContentType);
            }
            relationshipMap[oldId] = newId;
            foreach (var attribute in group) attribute.Value = newId;
        }
        RemapDrawingIds(original, replacement);
        selected[0].AddBeforeSelf(replacement);
        foreach (var node in selected) node.Remove();
        var after = FlatNodes(body).ToArray();
        var insertedCount = after.Length - (nodes.Length - selected.Length);
        Require(after.Take(rangeStart).Select(x => HashElements([x])).SequenceEqual(before.Take(rangeStart)) &&
            after.Skip(rangeStart + insertedCount).Select(x => HashElements([x])).SequenceEqual(before.Skip(rangeEnd)), "Unselected blocks changed");
        Require(HashElements(body.Elements(W + "sectPr")) == sectionBefore, "Terminal section properties changed");
        output["word/document.xml"] = Serialize(document);
        if (refs.Length > 0) {
            output["word/_rels/document.xml.rels"] = Serialize(rels);
            output["[Content_Types].xml"] = Serialize(types);
        }
        VerifyPreservedParts(original, output);
        Require(output.Count <= 5000 && output.Values.Sum(x => (long)x.Length) <= 209_715_200, "Resulting DOCX exceeds package limits");
        var directory = Path.GetDirectoryName(Path.GetFullPath(targetDocx))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".library-export-" + Guid.NewGuid().ToString("N") + ".docx");
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                foreach (var pair in output) { var entry = zip.CreateEntry(pair.Key, CompressionLevel.Optimal); using var dest = entry.Open(); dest.Write(pair.Value); }
            WordDocuments.CheckPackage(temporary);
            var actual = BookStructure.Read(temporary);
            Require(HashElements(actual) == HashElements(after), "Written DOCX block verification failed");
            Require(FileHash(sourceDocx) == sourceHash, "Source changed during export");
            var result = new RenderResult(sourceHash, FileHash(temporary), nodes.Length, after.Length, rangeStart, rangeEnd,
                insertedCount, selectedHash, HashElements(after.Skip(rangeStart).Take(insertedCount)), true, relationshipMap);
            File.Move(temporary, targetDocx, false);
            return result;
        } finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    static IEnumerable<XElement> FlatNodes(XElement body)
    {
        foreach (var node in body.Elements().Where(x => x.Name != W + "sectPr"))
            if (node.Name == W + "sdt" && node.Element(W + "sdtContent") is XElement content)
                foreach (var child in FlatNodes(content)) yield return child;
            else yield return node;
    }

    static void ApplyLabel(List<XElement> blocks, string label)
    {
        var first = blocks[0];
        var visibleText = first.Name == W + "p" ? first.Descendants(W + "t").Where(t => !t.Ancestors(W + "r").Any(r => r.Element(W + "rPr")?.Element(W + "vanish") != null)).ToArray() : [];
        if (first.Name != W + "p" || WordDocuments.IsPdfRaster(first) || visibleText.Length == 0) {
            // Do not inherit the 1pt hidden-label defaults used by source raster DOCX.
            // Printed source numbering is immutable pixels, so identify the new occurrence explicitly.
            var raster = WordDocuments.IsPdfRaster(first);
            var paragraph = new XElement(W + "p",
                new XElement(W + "pPr",
                    new XElement(W + "keepNext"),
                    new XElement(W + "keepLines"),
                    new XElement(W + "spacing", new XAttribute(W + "before", 0), new XAttribute(W + "after", 60), new XAttribute(W + "line", 280), new XAttribute(W + "lineRule", "atLeast")),
                    new XElement(W + "ind", new XAttribute(W + "left", first.Element(W + "pPr")?.Element(W + "ind")?.Attribute(W + "left")?.Value ?? "0"), new XAttribute(W + "right", 0), new XAttribute(W + "firstLine", 0)),
                    new XElement(W + "numPr", new XElement(W + "numId", new XAttribute(W + "val", 0)))),
                new XElement(W + "r",
                    new XElement(W + "rPr",
                        new XElement(W + "rFonts", new XAttribute(W + "ascii", "Noto Serif CJK SC"), new XAttribute(W + "hAnsi", "Noto Serif CJK SC"), new XAttribute(W + "eastAsia", "Noto Serif CJK SC"), new XAttribute(W + "cs", "Noto Serif CJK SC")),
                        new XElement(W + "sz", new XAttribute(W + "val", 22)),
                        new XElement(W + "szCs", new XAttribute(W + "val", 22)),
                        new XElement(W + "color", new XAttribute(W + "val", "000000")),
                        new XElement(W + "vanish", new XAttribute(W + "val", 0)),
                        new XElement(W + "webHidden", new XAttribute(W + "val", 0))),
                    new XElement(W + "t", raster ? label + "（替换题，图中编号为原稿编号）" : "题号：" + label)));
            // Keep the visible label with an incoming raster that starts a page.
            var pageBreak = first.Element(W + "pPr")?.Element(W + "pageBreakBefore");
            if (pageBreak != null) { paragraph.Element(W + "pPr")!.AddFirst(new XElement(pageBreak)); pageBreak.Remove(); }
            blocks.Insert(0, paragraph);
            return;
        }
        var match = LabelPrefix.Match(string.Concat(visibleText.Select(x => x.Value)));
        if (match.Success) {
            var remaining = match.Length;
            foreach (var text in visibleText) { var take = Math.Min(remaining, text.Value.Length); text.Value = text.Value[take..]; remaining -= take; if (remaining == 0) break; }
        }
        var pPr = first.Element(W + "pPr");
        pPr?.Elements(W + "numPr").Remove();
        var run = new XElement(W + "r", new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), label + " "));
        if (pPr == null) first.AddFirst(run); else pPr.AddAfterSelf(run);
    }

    static void ImportFormatting(Dictionary<string, byte[]> original, Dictionary<string, byte[]> output,
        Dictionary<string, byte[]>? context, List<XElement> blocks)
    {
        var styleRefs = blocks.SelectMany(x => x.DescendantsAndSelf()).Where(x => x.Name.Namespace == W && x.Name.LocalName is "pStyle" or "rStyle" or "tblStyle").ToArray();
        var nums = blocks.SelectMany(x => x.Descendants(W + "numId")).Where(x => (string?)x.Attribute(W + "val") != "0").ToArray();
        if (context == null) {
            Require(styleRefs.Length == 0 && nums.Length == 0, "Styled or numbered replacement requires its immutable source DOCX");
            return;
        }
        var incoming = context.TryGetValue("word/styles.xml", out var bytes) ? ParseDocument(bytes) : new XDocument(new XElement(W + "styles"));
        var target = original.TryGetValue("word/styles.xml", out var targetBytes) ? ParseDocument(targetBytes) : new XDocument(new XElement(W + "styles"));
        Require(HashElements(incoming.Root!.Elements(W + "docDefaults")) == HashElements(target.Root!.Elements(W + "docDefaults")), "Source document defaults differ; explicit formatting conversion is required");
        // A copied style can still depend on a source-only embedded font. Refuse that
        // unsupported dependency instead of silently letting Word substitute a font.
        bool FontPart(string path) => path is "word/fontTable.xml" or "word/_rels/fontTable.xml.rels" || path.StartsWith("word/fonts/", StringComparison.Ordinal);
        if (context.Keys.Any(x => x.StartsWith("word/fonts/", StringComparison.Ordinal)) || context.ContainsKey("word/_rels/fontTable.xml.rels")) {
            var sourceFonts = context.Where(x => FontPart(x.Key)).Select(x => x.Key + ":" + BytesHash(x.Value)).Order().ToArray();
            var targetFonts = original.Where(x => FontPart(x.Key)).Select(x => x.Key + ":" + BytesHash(x.Value)).Order().ToArray();
            Require(sourceFonts.SequenceEqual(targetFonts), "Source embedded font context differs; explicit font import is required");
        }
        foreach (var type in new[] { "character", "table" }) {
            IEnumerable<XElement> Defaults(XDocument doc) => doc.Root!.Elements(W + "style").Where(x => (string?)x.Attribute(W + "type") == type && (string?)x.Attribute(W + "default") is "1" or "true" or "on");
            Require(HashElements(Defaults(incoming)) == HashElements(Defaults(target)), "Source default " + type + " style differs; explicit formatting conversion is required");
        }
        bool HasTheme(XElement x) => x.DescendantsAndSelf().Attributes().Any(a => a.Name.LocalName.Contains("Theme", StringComparison.OrdinalIgnoreCase));
        if (HasTheme(incoming.Root!) || blocks.Any(HasTheme)) {
            var sourceThemes = context.Where(x => x.Key.StartsWith("word/theme/", StringComparison.Ordinal)).Select(x => x.Key + ":" + BytesHash(x.Value)).Order().ToArray();
            var targetThemes = original.Where(x => x.Key.StartsWith("word/theme/", StringComparison.Ordinal)).Select(x => x.Key + ":" + BytesHash(x.Value)).Order().ToArray();
            Require(sourceThemes.SequenceEqual(targetThemes), "Source theme differs; explicit theme conversion is required");
        }
        var sourceStyles = incoming.Root.Elements(W + "style").ToDictionary(x => (string)x.Attribute(W + "styleId")!, StringComparer.Ordinal);
        var used = styleRefs.Select(x => (string?)x.Attribute(W + "val") ?? "").ToHashSet(StringComparer.Ordinal);
        var implicitParagraph = sourceStyles.Values.FirstOrDefault(x => (string?)x.Attribute(W + "type") == "paragraph" && (string?)x.Attribute(W + "default") is "1" or "true" or "on")?.Attribute(W + "styleId")?.Value;
        if (implicitParagraph != null) used.Add(implicitParagraph);
        var queue = new Queue<string>(used);
        while (queue.TryDequeue(out var id)) {
            Require(sourceStyles.TryGetValue(id, out var style), "Replacement style definition missing: " + id);
            foreach (var link in style!.Elements().Where(x => x.Name.Namespace == W && x.Name.LocalName is "basedOn" or "next" or "link"))
                if ((string?)link.Attribute(W + "val") is string dependency && used.Add(dependency)) queue.Enqueue(dependency);
        }
        var prefix = "Library" + Guid.NewGuid().ToString("N")[..12] + "_";
        // Rename the complete required closure; same-id definitions in the original are untouched.
        var styleMap = used.ToDictionary(id => id, id => prefix + id, StringComparer.Ordinal);
        foreach (var id in used) {
            var copy = new XElement(sourceStyles[id]); copy.Attribute(W + "default")?.Remove();
            copy.SetAttributeValue(W + "styleId", styleMap[id]);
            foreach (var link in copy.Descendants().Where(x => x.Name.Namespace == W && x.Name.LocalName is "basedOn" or "next" or "link" or "pStyle" or "rStyle" or "tblStyle"))
                if ((string?)link.Attribute(W + "val") is string value && styleMap.TryGetValue(value, out var mapped)) link.SetAttributeValue(W + "val", mapped);
            Require(!copy.Descendants(W + "numId").Any(x => (string?)x.Attribute(W + "val") != "0"), "Numbered styles require explicit expansion before replacement");
            target.Root.Add(copy);
        }
        foreach (var reference in styleRefs) reference.SetAttributeValue(W + "val", styleMap[(string)reference.Attribute(W + "val")!]);
        if (implicitParagraph != null) foreach (var p in blocks.SelectMany(x => x.DescendantsAndSelf(W + "p"))) {
            var properties = p.Element(W + "pPr");
            if (properties == null) { properties = new XElement(W + "pPr"); p.AddFirst(properties); }
            if (properties.Element(W + "pStyle") == null) properties.AddFirst(new XElement(W + "pStyle", new XAttribute(W + "val", styleMap[implicitParagraph])));
        }
        if (used.Count > 0) {
            output["word/styles.xml"] = Serialize(target);
            Require(original.ContainsKey("word/styles.xml"), "Target has no style part relationship");
        }
        if (nums.Length == 0) return;
        Require(context.ContainsKey("word/numbering.xml") && original.ContainsKey("word/numbering.xml"), "Numbering part missing; expand numbering before replacement");
        var sourceNumbers = ParseDocument(context["word/numbering.xml"]);
        var targetNumbers = ParseDocument(original["word/numbering.xml"]);
        var numMap = new Dictionary<string, string>(); var abstractMap = new Dictionary<string, string>();
        int Next(string element, string attribute) => targetNumbers.Root!.Elements(W + element).Select(x => int.Parse((string)x.Attribute(W + attribute)!)).DefaultIfEmpty(0).Max() + 1;
        foreach (var id in nums.Select(x => (string)x.Attribute(W + "val")!).Distinct()) {
            var number = sourceNumbers.Root!.Elements(W + "num").SingleOrDefault(x => (string?)x.Attribute(W + "numId") == id) ?? throw Fail("Numbering instance missing");
            var absId = (string?)number.Element(W + "abstractNumId")?.Attribute(W + "val") ?? throw Fail("Abstract numbering missing");
            if (!abstractMap.TryGetValue(absId, out var newAbs)) {
                var abs = new XElement(sourceNumbers.Root.Elements(W + "abstractNum").SingleOrDefault(x => (string?)x.Attribute(W + "abstractNumId") == absId) ?? throw Fail("Abstract numbering missing"));
                Require(!abs.Descendants().Any(x => x.Name == W + "lvlPicBulletId" || x.Name == W + "numStyleLink" || x.Name == W + "styleLink" || x.Name == W + "pStyle"), "Linked or picture numbering is unsupported");
                newAbs = Next("abstractNum", "abstractNumId").ToString(); abstractMap[absId] = newAbs; abs.SetAttributeValue(W + "abstractNumId", newAbs);
                var firstNum = targetNumbers.Root!.Element(W + "num"); if (firstNum == null) targetNumbers.Root.Add(abs); else firstNum.AddBeforeSelf(abs);
            }
            var clone = new XElement(number); var newNum = Next("num", "numId").ToString(); numMap[id] = newNum;
            clone.SetAttributeValue(W + "numId", newNum); clone.Element(W + "abstractNumId")!.SetAttributeValue(W + "val", newAbs); targetNumbers.Root!.Add(clone);
        }
        foreach (var n in nums) n.SetAttributeValue(W + "val", numMap[(string)n.Attribute(W + "val")!]);
        output["word/numbering.xml"] = Serialize(targetNumbers);
    }

    static void VerifyContextAsset(Dictionary<string, byte[]> context, string id, string hash)
    {
        var rels = ParseDocument(Required(context, "word/_rels/document.xml.rels"));
        var rel = rels.Root!.Elements().SingleOrDefault(x => (string?)x.Attribute("Id") == id) ?? throw Fail("Asset relationship missing in immutable source");
        Require(((string?)rel.Attribute("Type"))?.EndsWith("/image", StringComparison.Ordinal) == true && (string?)rel.Attribute("TargetMode") != "External", "Only embedded image relationships are supported");
        Require(BytesHash(Required(context, ResolvePart((string)rel.Attribute("Target")!))) == hash, "Asset differs from immutable source DOCX");
    }
    static void RemapDrawingIds(Dictionary<string, byte[]> source, IEnumerable<XElement> replacement)
    {
        uint next = source.Where(x => x.Key.StartsWith("word/", StringComparison.Ordinal) && x.Key.EndsWith(".xml", StringComparison.Ordinal))
            .SelectMany(x => ParseDocument(x.Value).Descendants(WP + "docPr")).Select(x => uint.TryParse((string?)x.Attribute("id"), out var n) ? n : 0).DefaultIfEmpty().Max();
        foreach (var p in replacement.SelectMany(x => x.Descendants(WP + "docPr"))) p.SetAttributeValue("id", checked(++next));
    }
    static void VerifyPreservedParts(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after)
    {
        var changed = new HashSet<string> { "word/document.xml", "word/_rels/document.xml.rels", "[Content_Types].xml", "word/styles.xml", "word/numbering.xml" };
        foreach (var pair in before) {
            Require(after.ContainsKey(pair.Key), "Original package part removed");
            if (!changed.Contains(pair.Key)) Require(pair.Value.AsSpan().SequenceEqual(after[pair.Key]), "Unselected package part changed: " + pair.Key);
        }
        foreach (var path in new[] { "word/styles.xml", "word/numbering.xml", "word/_rels/document.xml.rels", "[Content_Types].xml" })
            if (before.TryGetValue(path, out var old) && after.TryGetValue(path, out var current)) {
                var oldRoot = ParseDocument(old).Root!; var newRoot = ParseDocument(current).Root!;
                var remaining = newRoot.Elements().Select(x => HashElements([x])).ToList();
                foreach (var child in oldRoot.Elements()) { var hash = HashElements([child]); Require(remaining.Remove(hash), "Original formatting or relationship definition changed"); }
            }
    }
    static void EnsureType(XDocument types, string part, string contentType)
    {
        var extension = Path.GetExtension(part).TrimStart('.');
        if (types.Root!.Elements(CT + "Default").Any(x => (string?)x.Attribute("Extension") == extension && (string?)x.Attribute("ContentType") == contentType)) return;
        if (types.Root.Elements(CT + "Override").Any(x => (string?)x.Attribute("PartName") == "/" + part && (string?)x.Attribute("ContentType") == contentType)) return;
        types.Root.Add(new XElement(CT + "Override", new XAttribute("PartName", "/" + part), new XAttribute("ContentType", contentType)));
    }
    static string ResolvePart(string target)
    {
        Require(!string.IsNullOrWhiteSpace(target) && !target.Contains('\\') && !target.StartsWith("//", StringComparison.Ordinal) &&
            (target.StartsWith('/') || !Uri.TryCreate(target, UriKind.Absolute, out _)), "Invalid image part target");
        var uri = new Uri(new Uri("https://package.invalid/word/document.xml"), target);
        Require(uri.Host == "package.invalid" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment), "Invalid package relationship");
        return Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
    }
    static Dictionary<string, byte[]> ReadPackage(string path)
    {
        using var zip = ZipFile.OpenRead(path); var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries) { using var stream = entry.Open(); using var buffer = new MemoryStream(); stream.CopyTo(buffer); Require(result.TryAdd(entry.FullName, buffer.ToArray()), "Duplicate package entry"); }
        return result;
    }
    static byte[] Required(Dictionary<string, byte[]> parts, string path) => parts.TryGetValue(path, out var bytes) ? bytes : throw Fail("Missing DOCX part: " + path);
    static XDocument ParseDocument(byte[] bytes) { using var stream = new MemoryStream(bytes); using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 209_715_200 }); return XDocument.Load(reader); }
    static XElement ParseElement(string xml) => ParseDocument(Encoding.UTF8.GetBytes(xml)).Root ?? throw Fail("Empty XML block");
    static byte[] Serialize(XDocument document) { using var stream = new MemoryStream(); using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false })) document.Save(writer); return stream.ToArray(); }
    static string HashElements(IEnumerable<XElement> elements)
    {
        using var stream = new MemoryStream(); using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) foreach (var element in elements) Canonical(writer, element);
        return BytesHash(stream.ToArray());
    }
    static void Canonical(BinaryWriter writer, XElement element)
    {
        writer.Write((byte)1); writer.Write(element.Name.ToString());
        foreach (var attribute in element.Attributes().Where(x => !x.IsNamespaceDeclaration).OrderBy(x => x.Name.ToString(), StringComparer.Ordinal)) { writer.Write((byte)2); writer.Write(attribute.Name.ToString()); writer.Write(attribute.Value); }
        foreach (var node in element.Nodes()) switch (node) { case XElement child: Canonical(writer, child); break; case XText text: writer.Write((byte)3); writer.Write(text.Value); break; case XComment comment: writer.Write((byte)4); writer.Write(comment.Value); break; default: writer.Write((byte)5); writer.Write(node.ToString()); break; }
        writer.Write((byte)0);
    }
    static string BytesHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static string FileHash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
    static InvalidDataException Fail(string message) => new("Library replacement rejected: " + message);
    static void Require(bool condition, string message) { if (!condition) throw Fail(message); }
}
