namespace LocalLens;

internal static class PixelLabelsTests
{
    internal static void Run(Action<bool,string> require)
    {
        using var source=new Bitmap(180,74,System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        var f=new Frame(source);
        const int background=0x486074,stroke=0xffe083,shade=0x151515;
        Array.Fill(f.Pixels,background);
        require(PixelLabels.Find(f,()=>false).Count==0,"pixel pass ignores flat panels");
        for(int x=0;x<f.W;x++)f.Pixels[12*f.W+x]=stroke;
        require(PixelLabels.Find(f,()=>false).Count==0,"pixel pass ignores isolated borders");
        // Generic repeated stems, without a font table or a word template.
        for(int pass=0;pass<=1;pass++)
        for(int k=0;k<8;k++)
        for(int y=0;y<8;y++)
        for(int x=0;x<5;x++)
        {
            if(x!=0 && x!=4 && y!=3)continue;
            int shift=1-pass;
            f.Pixels[(32+y+shift)*f.W+40+k*7+x+shift]=pass==0?shade:stroke;
        }
        var result=PixelLabels.Find(f,()=>false);
        require(result.Any(r=>r.Colour==stroke&&r.Ink==new Rectangle(40,32,54,8)),
            "pixel pass measures the foreground independently of its shadow");
        require(PixelLabels.Find(f,()=>true).Count==0&&PixelLabels.Read(f,new WindowsText(),()=>true).Count==0,
            "pixel pass stops before OCR on a cancelled scene");
        require(PixelLabels.Candidate("New Game")=="New Game"&&PixelLabels.Candidate("Играть")==null&&
            PixelLabels.Candidate("New Ѕаve")==null&&PixelLabels.Candidate("12345")==null,
            "pixel pass requires an English command with lexical support");
        require(PixelLabels.Agree("New Game",null,"New Game",null,false)=="New Game" &&
            PixelLabels.Agree("New Game",null,"Next Game",null,false)==null&&
            PixelLabels.Agree(null,null,"New Game","New Game",false)==null&&
            PixelLabels.Agree("New Game","New Game","New Game","New Game",true)==null,
            "pixel pass rejects disagreement, English-only speculation and Cyrillic overlap");
    }
}
