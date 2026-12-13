using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System.Xml.Linq;
using DR = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
namespace Siyue;
public partial class WordDocuments {
    public static (byte[] Docx,ContentBlock[] Blocks,string? Mime) CustomQuestionPackage(string text,byte[]? image){
        var blocks=text.Split('\n').Where(t=>t.Length>0).Select(line=>Block(new XElement(W+"p",new XElement(W+"r",new XElement(W+"t",new XAttribute(XNamespace.Xml+"space","preserve"),line))))).ToList();string? mime=null;
        using var buffer=new MemoryStream();using(var doc=WordprocessingDocument.Create(buffer,WordprocessingDocumentType.Document,true)){
            var main=doc.AddMainDocumentPart();main.Document=new Document(new Body(new Paragraph(new Run(new Text("老师自供题")))));
            if(image!=null){var (width,height,png)=ImageSize(image);Guard.That(width>0&&height>0&&(long)width*height<=40_000_000,"图片尺寸无效或过大");mime=png?"image/png":"image/jpeg";var part=main.AddImagePart(png?ImagePartType.Png:ImagePartType.Jpeg);using var stream=new MemoryStream(image);part.FeedData(stream);
                var scale=Math.Min(6_000_000d/width,9_000_000d/height);long cx=(long)(width*scale),cy=(long)(height*scale);
                var drawing=new Drawing(new DW.Inline(new DW.Extent{Cx=cx,Cy=cy},new DW.DocProperties{Id=1,Name="自供题原图"},
                    new DR.Graphic(new DR.GraphicData(new PIC.Picture(new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties{Id=0,Name="原图"},new PIC.NonVisualPictureDrawingProperties()),
                        new PIC.BlipFill(new DR.Blip{Embed=main.GetIdOfPart(part)},new DR.Stretch(new DR.FillRectangle())),
                        new PIC.ShapeProperties(new DR.Transform2D(new DR.Offset{X=0,Y=0},new DR.Extents{Cx=cx,Cy=cy}),new DR.PresetGeometry(new DR.AdjustValueList()){Preset=DR.ShapeTypeValues.Rectangle}))){Uri="http://schemas.openxmlformats.org/drawingml/2006/picture"})){DistanceFromTop=0,DistanceFromBottom=0,DistanceFromLeft=0,DistanceFromRight=0});
                blocks.Add(Block(XElement.Parse(new Paragraph(new Run(drawing)).OuterXml)));
            }
        }return(buffer.ToArray(),blocks.ToArray(),mime);
    }
}
