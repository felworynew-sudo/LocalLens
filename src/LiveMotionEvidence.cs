namespace LocalLens;

internal static class LiveMotionEvidence
{
    // Bridge only an opacity/tint transient over a known flat background.
    // Read every original glyph and every gap, including spaces and counters.
    // A blank, newly occluded, recoloured, clipped or extended word must fail.
    internal static bool Confirms(LabelPatch patch,Frame frame,Point delta)
    {
        var b=patch.Box;
        if(patch.Plane!=null||b.Width is <28 or >650||b.Height is <8 or >64||
           b.Width*b.Height>16384||patch.Mask.Length<48||patch.Mask.Length>b.Width*b.Height*.68)return false;
        int left=b.Left+delta.X,top=b.Top+delta.Y;
        if(left<1||top<1||left+b.Width>=frame.W||top+b.Height>=frame.H)return false;
        int bg=patch.Mask[patch.Mask.Length/2].Background;
        int fg=patch.Foreground.ToArgb()&0xffffff;
        if(Frame.Diff(fg,bg)<96)return false;
        int background=0,strong=0;
        foreach(var s in patch.Samples){
            int x=s.X+delta.X,y=s.Y+delta.Y;
            if((uint)x>=(uint)frame.W||(uint)y>=(uint)frame.H)return false;
            int c=frame.At(x,y);
            if(!b.Contains(s.X,s.Y)){
                if(Frame.Diff(c,s.Value)>16)return false;
                background++;
                continue;
            }
            int contrast=Frame.Diff(s.Value,bg);
            if(contrast<72)continue;
            if(Frame.Diff(c,s.Value)>84 || Frame.Diff(c,bg)*100<contrast*55)return false;
            strong++;
        }
        if(strong<10||background<6)return false;

        int r=(fg>>16)-(bg>>16);
        int g=((fg>>8)&255)-((bg>>8)&255);
        int k=(fg&255)-(bg&255);
        int norm=r*r+g*g+k*k;
        int count=b.Width*b.Height;
        Span<ulong> mask=stackalloc ulong[(count+63)/64];
        mask.Clear();
        int weak=0;
        foreach(var m in patch.Mask){
            if(!b.Contains(m.X,m.Y)||Frame.Diff(m.Background,bg)>10)return false;
            int at=(m.Y-b.Y)*b.Width+m.X-b.X;
            mask[at>>6]|=1UL<<(at&63);
            int c=frame.At(m.X+delta.X,m.Y+delta.Y);
            if(Frame.Diff(c,bg)<8){
                if(++weak*100>patch.Mask.Length*3)return false;
                continue;
            }
            // The live colour must remain on the same ink-to-background ray.
            int rr=(c>>16)-(bg>>16);
            int gg=((c>>8)&255)-((bg>>8)&255);
            int kk=(c&255)-(bg&255);
            int dot=r*rr+g*gg+k*kk;
            if(dot<=0 || (long)dot*dot*100<(long)norm*(rr*rr+gg*gg+kk*kk)*87)return false;
        }
        int index=0;
        for(int y=top;y<top+b.Height;y++)
            for(int x=left;x<left+b.Width;x++,index++)
                if((mask[index>>6]&(1UL<<(index&63)))==0 && Frame.Diff(frame.At(x,y),bg)>35)return false;
        return true;
    }
}
