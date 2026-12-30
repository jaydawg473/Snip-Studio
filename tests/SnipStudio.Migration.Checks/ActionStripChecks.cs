using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckActionStrip()
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using var face = new Font("Segoe UI",14,GraphicsUnit.Pixel);
        using var icon = new Font("Segoe MDL2 Assets",16,GraphicsUnit.Pixel);
        using var close = new Font("Segoe MDL2 Assets",11,GraphicsUnit.Pixel);
        using var page = new Font("Segoe MDL2 Assets",15,GraphicsUnit.Pixel);
        using var source = new Bitmap(480,150);
        var body = new TextLineRegion { Text="Keep this row", Bounds=new Rectangle(16,69,90,14) };
        var read = new TextRecognitionResult { Available=true };
        var strip = new TextLineRegion();
        void Start()
        {
            using var g = Graphics.FromImage(source);
            g.Clear(Color.White);
            read = new TextRecognitionResult { Available=true };
            strip = new TextLineRegion();
            read.Lines.Add(strip);
            read.Lines.Add(body);
        }
        void Draw(string text,Font font,int x,string? recognized=null)
        {
            using (var g = Graphics.FromImage(source))
                TextRenderer.DrawText(g,text,font,new Point(x,10),Color.Black,Color.White,flags);
            if (recognized==null) return;
            int left=x+96, top=34, right=x, bottom=10;
            for (int y=10;y<34;y++)
            for (int u=x-1;u<x+96;u++)
            {
                if (source.GetPixel(u,y).G==255) continue;
                left=Math.Min(left,u);
                right=Math.Max(right,u+1);
                top=Math.Min(top,y);
                bottom=Math.Max(bottom,y+1);
            }
            var bounds=Rectangle.FromLTRB(left,top,right,bottom);
            strip.Words.Add(new TextWordRegion { Text=recognized, Bounds=bounds });
            strip.Bounds=strip.Bounds.IsEmpty ? bounds : RectangleF.Union(strip.Bounds,bounds);
            strip.Text=string.Join(" ",strip.Words.Select(w=>w.Text));
            read.RawText=read.Text=strip.Text+Environment.NewLine+body.Text;
        }
        void Recover() => OcrFontProof.RecoverActionStrip(read,source,default);
        Start();
        Draw("\uE72A",icon,15);
        Draw("Publish",face,42,"PubIish");
        Draw("\uE74D",icon,147);
        Draw("Store",face,174,"Stare");
        read.RecoveryRawText="Publish Store";
        Recover();
        Check(read.Lines[0]==strip && read.ProtectedGraphics.Count==0,
            "An unsupported stem change leaves the whole toolbar intact");
        Start();
        Draw("\uE72A",icon,15);
        Draw("Publish",face,42,"Publish");
        Draw("\uE74D",icon,147);
        Draw("Store",face,174,"Stare");
        read.RecoveryRawText="Publish Store";
        string raw=read.RawText;
        var point=Point.Round(strip.Words[1].Bounds.Location);
        point.Offset(-2,0);
        source.SetPixel(point.X,point.Y,Color.FromArgb(254,255,255));
        Recover();
        Check(read.Text==raw && read.Lines[0]==strip && read.ProtectedGraphics.Count==0,
            "Reject a one-channel mismatch without partially splitting an action row");
        source.SetPixel(point.X,point.Y,Color.White);
        Recover();
        Check(read.Lines.Count==3 && read.Lines[0].Text=="Publish" && read.Lines[1].Text=="Store" &&
            read.Lines[1].Words.Single().Bounds==strip.Words[1].Bounds && read.Lines[2]==body &&
            read.RawText==raw && read.RecoveryRawText=="Publish Store" && read.ProtectedGraphics.Count==2,
            "Verify a changed command against its raster and preserve geometry, raw reads and body");
        Start();
        Draw("\uE8A5",page,14,"O");
        Draw("report.doc",face,40,"report.doc");
        Draw("X",face,135,"X");
        Draw("\uE8A5",page,180,"O");
        Draw("data.xls",face,207,"data.xls");
        Recover();
        Check(read.Lines[0]==strip && read.ProtectedGraphics.Count==0,
            "A real letter between filenames cannot be removed as a tab close button");
        using (var g=Graphics.FromImage(source)) g.FillRectangle(Brushes.White,128,6,36,30);
        using (var g=Graphics.FromImage(source))
            TextRenderer.DrawText(g,"\uE8BB",close,new Point(135,13),Color.Black,Color.White,flags);
        strip.Words[2].Bounds=new Rectangle(135,13,11,11);
        Recover();
        Check(read.Lines.Count==3 && read.Lines[0].Text=="report.doc" && read.Lines[1].Text=="data.xls" &&
            read.ProtectedGraphics.Count==3 && read.RawText.Contains(" X "),
            "Protect each icon only when the complete tab row is verified");
        Start();
        Draw("Tools",face,16,"Tools");
        Draw("Tasks",face,74,"Tasks");
        Draw("About",face,132,"About");
        Recover();
        Check(read.Lines[0]==strip,"Wide spaces on their own do not identify menu items");
        using (var g=Graphics.FromImage(source)) g.DrawLine(Pens.Silver,195,5,195,34);
        Recover();
        Check(read.Lines.Count==4 && read.Lines[1].Text=="Tasks" && read.Lines[3]==body,
            "Split regular menu entries with an adjoining separator");
    }
}
