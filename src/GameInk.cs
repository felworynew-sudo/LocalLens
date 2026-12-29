namespace LocalLens;

internal sealed partial class Live
{
    // Opaque HUD ink over a transparent game view. Match every bright pixel,
    // its colour and position, including gaps between glyphs. Do not retain
    // the frame. An overlay changing text, moving or fading fails the check.
    // A sky with blue=255 can fill all gaps in white HUD lettering.
    // Only use the white mask for compact captions with dense, distributed
    // opaque strokes. The entire binary mask (including gaps) must recur.
    const int WhiteGlyphs=-2;
    // Dense saturated colour captions (cyan+yellow, red+yellow or a single
    // ink colour) need exact stroke colours instead of a generic bright mask.
    // Same compact scope as white; 150% two-colour text is wider than 320 px.
    const int ColourGlyphs=-3,GlyphMaxW=440,GlyphMaxH=45,GlyphColours=8;
    readonly record struct HudPalette(int Primary,int Secondary);
    static ulong HudAnchor(Frame f,Rectangle b,out int solid)=>HudAnchor(f,b,out solid,out _);
    static ulong HudAnchor(Frame f,Rectangle b,out int solid,out HudPalette palette){
        palette=default;
        ulong full=HudInk(f,b,out solid);
        if(b.Width is <40 or >GlyphMaxW||b.Height is <12 or >GlyphMaxH)return full;
        // Prefer exact stroke colours even when the generic mask currently
        // succeeds: a later bright sky must not invalidate that mask.
        ulong colour=ColourGlyphsInk(f,b,out palette);
        if(colour!=0){solid=ColourGlyphs;return colour;}
        if(full!=0&&solid!=0xffffff)return full;
        ulong white=HudInk(f,b,WhiteGlyphs);
        if(white==0)return full;
        solid=WhiteGlyphs;
        return white;
    }
    static ulong HudInk(Frame f,Rectangle b,int solid=-1)=>HudInk(f,b,out _,solid);
    static ulong HudInk(Frame f,Rectangle b,out int solid,int ink=-1){
        solid=-1;
        int other=0;
        bool mixed=false;
        // Two-colour game text at 150% scaling can be 440x45.
        // Bound the walk to 80 KiB without sampling or relaxing the match.
        if(b.Width is <18 or >640||b.Height is <8 or >52||b.Width*b.Height>20*1024||
           b.X<0||b.Y<0||b.Right>f.W||b.Bottom>f.H)return 0;
        if(ink==ColourGlyphs){
            ulong colour=ColourGlyphsInk(f,b,out _);
            if(colour!=0)solid=ColourGlyphs;
            return colour;
        }
        ulong hash=14695981039346656037UL;
        int n=0,edges=0,rows=0,lo=b.Width,hi=0;
        for(int y=0;y<b.Height;y++){
            int at=(y+b.Top)*f.W+b.Left;
            bool last=false,any=false;
            for(int x=0;x<b.Width;x++){
                int c=f.Pixels[at+x]&0xffffff;
                bool bright=ink==WhiteGlyphs?c==0xffffff:
                    (c&255)>=250||((c>>8)&255)>=250||(c>>16)>=250;
                // A flat-colour caption can pass over bright clouds or lights.
                // Keep every original stroke and gap of that exact colour.
                // Reject a new large highlight or a panel covering the region.
                if(bright&&ink>=0&&c!=ink){
                    if(++other>b.Width*b.Height/12)return 0;
                    bright=false;
                }
                if(bright){
                    if(solid==-1)solid=c;
                    else if(solid!=c)mixed=true;
                }
                if(bright!=last)edges++;
                last=bright;
                if(!bright)continue;
                n++;any=true;lo=Math.Min(lo,x);hi=Math.Max(hi,x);
                ulong key=((ulong)(uint)(y*b.Width+x)<<24)|(uint)c;
                hash=unchecked((hash^key)*1099511628211UL);
            }
            if(any)rows++;
        }
        // A short two-glyph hint needs an exact single-colour signature.
        // Never promote sparse, mixed or barely visible fragments.
        if(ink==WhiteGlyphs&&(n<Math.Max(80,b.Width)||edges<b.Width||
           rows<8||(hi-lo+1)*5<b.Width*4))return 0;
        if(b.Width<28&&(mixed||n<60||rows<8))return 0;
        if(mixed)solid=-1;
        // OCR rounds the top and bottom independently. A solid label may
        // have one extra row of padding in an odd-height rectangle.
        bool enoughRows=rows*2>=b.Height||solid>=0&&rows>=8&&rows*2+1==b.Height;
        return n>=40&&n*2<=b.Width*b.Height&&enoughRows&&edges>=Math.Max(24,b.Width/2)&&
            (hi-lo+1)*4>=b.Width*3?hash:0;
    }
    static bool PaletteInk(int c){
        // A white value next to a coloured label must invalidate the
        // translation when it changes. Pure white still uses WhiteGlyphs.
        if(c==0xffffff)return true;
        int r=(c>>16)&255,g=(c>>8)&255,bl=c&255;
        int hi=Math.Max(r,Math.Max(g,bl)),lo=Math.Min(r,Math.Min(g,bl));
        return hi>=250&&hi-lo>=64;
    }
    // Fixed stack tables, three bounded passes over at most a 440x45 caption.
    // No sampling, heap allocation or retained frame. The dominant exact ink
    // colours must look like thin distributed strokes; the hash then covers
    // every pixel of each selected colour, including gaps and strokes.
    static ulong ColourGlyphsInk(Frame f,Rectangle b,out HudPalette palette){
        palette=default;
        if(b.X<0||b.Y<0||b.Right>f.W||b.Bottom>f.H)return 0;
        if(b.Width is <40 or >GlyphMaxW||b.Height is <12 or >GlyphMaxH)return 0;
        int w=b.Width,area=w*b.Height;
        Span<int> cols=stackalloc int[GlyphColours];
        Span<int> counts=stackalloc int[GlyphColours];
        Span<int> n=stackalloc int[GlyphColours];
        Span<int> rows=stackalloc int[GlyphColours];
        Span<int> runs=stackalloc int[GlyphColours];
        Span<int> maxRun=stackalloc int[GlyphColours];
        cols.Clear();counts.Clear();n.Clear();rows.Clear();runs.Clear();maxRun.Clear();
        // Pass 1: small Space-Saving table of exact bright saturated colours.
        for(int y=0;y<b.Height;y++){
            int at=(y+b.Top)*f.W+b.Left;
            for(int x=0;x<w;x++){
                int c=f.Pixels[at+x]&0xffffff;
                if(!PaletteInk(c))continue;
                int s=-1;
                for(int i=0;i<GlyphColours;i++)if(counts[i]!=0&&cols[i]==c){s=i;break;}
                if(s>=0){counts[s]++;continue;}
                int min=0;
                for(int i=1;i<GlyphColours;i++)if(counts[i]<counts[min])min=i;
                cols[min]=c;counts[min]++;
            }
        }
        // Pass 2: exact pixel count, row coverage, strokes and runs per colour.
        for(int y=0;y<b.Height;y++){
            int at=(y+b.Top)*f.W+b.Left,prev=-1,run=0,rowMask=0;
            for(int x=0;x<w;x++){
                int c=f.Pixels[at+x]&0xffffff,s=-1;
                if(PaletteInk(c))
                    for(int i=0;i<GlyphColours;i++)if(counts[i]!=0&&cols[i]==c){s=i;break;}
                if(s<0){prev=-1;run=0;continue;}
                n[s]++;
                if((rowMask&(1<<s))==0){rowMask|=1<<s;rows[s]++;}
                if(s==prev)run++;else{runs[s]++;prev=s;run=1;}
                if(run>maxRun[s])maxRun[s]=run;
            }
        }
        // Keep up to two dominant thin-stroke colours. A flat panel fails the
        // run/density guards; a substantive third colour is ambiguous.
        int minInk=Math.Max(24,w/12),maxStroke=Math.Max(8,b.Height),cand=0,first=-1,second=-1,candidates=0;
        for(int i=0;i<GlyphColours;i++){
            if(counts[i]==0||n[i]<minInk||n[i]*2>area||rows[i]*4<b.Height||
               runs[i]*2<rows[i]*3||maxRun[i]>maxStroke)continue;
            cand|=1<<i;candidates++;
            if(first<0||n[i]>n[first]){second=first;first=i;}
            else if(second<0||n[i]>n[second])second=i;
        }
        if(first<0||second<0&&cols[first]==0xffffff)return 0;
        int cutoff=candidates>1?n[second]:n[first];
        for(int i=0;i<GlyphColours;i++)
            if((cand&(1<<i))!=0&&i!=first&&i!=second&&n[i]*3>=cutoff)return 0;
        // Cache only two colour values. Later frames walk the box once;
        // the transient sky cannot change which colours count as letters.
        palette=new HudPalette(cols[first],second>=0?cols[second]:-1);
        return MatchPalette(f,b,palette);
    }
    static ulong MatchPalette(Frame f,Rectangle b,HudPalette palette){
        if(b.X<0||b.Y<0||b.Right>f.W||b.Bottom>f.H)return 0;
        int w=b.Width,area=w*b.Height;
        ulong hash=14695981039346656037UL;
        int edges=0,total=0,keptRows=0,left=w,right=-1;
        for(int y=0;y<b.Height;y++){
            int at=(y+b.Top)*f.W+b.Left;
            bool last=false,any=false;
            for(int x=0;x<w;x++){
                int c=f.Pixels[at+x]&0xffffff;
                bool on=c==palette.Primary||c==palette.Secondary;
                if(on!=last)edges++;
                last=on;
                if(!on)continue;
                total++;any=true;
                if(x<left)left=x;if(x>right)right=x;
                ulong key=((ulong)(uint)(y*w+x)<<24)|(uint)c;
                hash=unchecked((hash^key)*1099511628211UL);
            }
            if(any)keptRows++;
        }
        return total>=Math.Max(64,w/4)&&total*2<=area&&keptRows>=8&&keptRows*2>=b.Height&&
            edges>=Math.Max(24,w/2)&&(right-left+1)*4>=w*3?hash:0;
    }
    static ulong MatchHud(Frame f,Rectangle b,int mode,HudPalette palette)=>
        mode==ColourGlyphs&&palette.Primary!=0?MatchPalette(f,b,palette):HudInk(f,b,mode);
    static bool PinnedInk(Entry e,Frame f)=>e.HudCode!=0&&e.Delta.IsEmpty&&
        e.Original.Box==e.HudBox&&MatchHud(f,e.HudBox,e.HudColor,e.Palette)==e.HudCode;
    // A longer OCR phrase can absorb a pinned word before its translation
    // is ready. Keep that verified word at its own coordinates, never stretched
    // over the new phrase. It has no separate tracking job or capture.
    static Entry OnScreen(Entry line)=>!line.Hidden&&line.Translation==null&&
        line.Preview==null&&line.HudFragment!=null?line.HudFragment:line;
    static bool KeepFragment(Entry pending,Entry word,Frame f)=>
        pending.Delta.IsEmpty&&!pending.Hidden&&!word.Hidden&&word.Translation!=null&&
        pending.Translation==null&&pending.Preview==null&&
        pending.Original.Box.Contains(word.Original.Box)&&PinnedInk(word,f);
    // The wider OCR box can include moving scenery. If it stops
    // matching, roll back to the exact, still visible glyphs. The failed
    // box must not also enter the hidden queue and later double-paint.
    static Entry? RestoreFragment(Entry pending,Frame frame){
        if(pending.HudFragment is not {Painted:true} word||!KeepFragment(pending,word,frame))return null;
        pending.HudFragment=null;
        return word;
    }
    // Called only for a second-pass patch which MergeReview has just
    // validated on the live frame via Motion.Track at zero displacement.
    static void AnchorReviewedWord(Entry line,Frame frame){
        if(!line.Delta.IsEmpty||line.IsUia||line.Original.Plane!=null)return;
        var b=line.Original.Box;
        ulong signature=HudAnchor(frame,b,out int colour,out var palette);
        // Generic mixed bright ink is not exact; explicit colour and the
        // white/saturated negative predicates are reproducible frame to frame.
        if(signature==0||colour==-1)return;
        line.HudCode=signature;
        line.HudBox=b;
        line.HudColor=colour;line.Palette=palette;
    }
    static bool ClipsPinnedWord(Entry line,Rectangle candidate,Frame frame)=>
        line.Painted&&line.Translation!=null&&!candidate.Contains(line.Original.Box)&&
        PinnedInk(line,frame);
    static void CheckHudInk(Action<bool,string> require){
        var wide=new Frame(new Size(512,48));
        var row=new Rectangle(0,0,440,45);
        void DrawWide(int bg){
            Array.Fill(wide.Pixels,bg);
            for(int y=3;y<42;y++)
                for(int x=1;x<440;x+=4)wide.Pixels[y*wide.W+x]=x<175?0xffff40:0xff4040;
        }
        DrawWide(0x1f3729);
        ulong rowCode=HudInk(wide,row,out var rowColour);
        DrawWide(0x839542);
        require(rowCode!=0&&rowColour<0&&HudInk(wide,row)==rowCode,
            "wide two-colour HUD stays anchored during background motion at 150 percent scale");
        wide.Pixels[3*wide.W+1]=0xff4040;
        require(HudInk(wide,row)!=rowCode&&HudInk(wide,new Rectangle(0,0,500,45))==0,
            "wide HUD rejects a single changed colour and caps work at 80 KiB");
        var f=new Frame(new Size(140,46));
        var b=new Rectangle(16,6,96,20);
        void Paint(bool remove){
            for(int y=0;y<20;y++)for(int x=0;x<96;x++)
                if(x%8<2&&! (remove&&x==17&&y==3))f.Pixels[(y+6)*f.W+16+x]=0xffff40;
        }
        // Frame intentionally uses uninitialized storage. Populate the
        // entire background like a real capture, including glyph gaps.
        Array.Fill(f.Pixels,0x28364c);
        Paint(false);ulong first=HudInk(f,b);
        Array.Fill(f.Pixels,0x557483);Paint(false);
        require(first!=0&&HudInk(f,b)==first,"colour HUD stays at the same pixels over changing scenery");
        ulong solid=HudInk(f,b,out int colour);
        f.Pixels[b.Y*f.W+b.X+3]=0xfefeff;
        require(colour==0xffff40&&HudInk(f,b,colour)==solid&&HudInk(f,b)!=solid,
            "a passing bright background pixel does not drop a solid HUD line");
        Array.Fill(f.Pixels,0x557483);Paint(true);
        require(HudInk(f,b,colour)!=solid,"solid HUD does not ignore a missing original pixel");
        require(HudInk(f,b)!=first,"HUD rejects a single changed stroke pixel");
        Array.Fill(f.Pixels,0xc0e2ff);
        for(int y=2;y<18;y++)for(int x=1;x<94;x+=4)f.Pixels[(b.Y+y)*f.W+b.X+x]=0xffffff;
        ulong white=HudAnchor(f,b,out int mode);
        for(int i=0;i<f.Pixels.Length;i++)if(f.Pixels[i]!=0xffffff)f.Pixels[i]=0x132732;
        require(white!=0&&mode==WhiteGlyphs&&HudInk(f,b,mode)==white&&HudAnchor(f,b,out _)==white,
            "exact white HUD survives blue sky and dark scenery");
        f.Pixels[(b.Y+2)*f.W+b.X+1]=0xfefeff;
        require(HudInk(f,b,mode)!=white,"a changed white stroke invalidates the HUD");
        Array.Fill(f.Pixels,0xffffff);
        require(HudInk(f,b,mode)==0,"a blank bright panel cannot masquerade as white letters");
        var tiny=new Rectangle(b.X,b.Y,21,17);
        Array.Fill(f.Pixels,0x28364c);Paint(false);
        var key=HudInk(f,tiny,out int flat);
        Array.Fill(f.Pixels,0x557483);Paint(false);
        require(key!=0&&HudInk(f,tiny,flat)==key,"narrow HUD caption survives a camera turn");
        var wordPatch=new LabelPatch(tiny,"View",Color.Yellow,[],[]);
        var word=new Entry(wordPatch,true){Translation="Вид",Painted=true};
        AnchorReviewedWord(word,f);
        require(PinnedInk(word,f),"additional OCR anchors verified colour HUD ink on a live frame");
        require(ClipsPinnedWord(word,new Rectangle(b.Left,b.Top,b.Width,14),f)&&
            !ClipsPinnedWord(word,b,f),"a partial OCR rectangle cannot evict a complete visible word");
        var pending=new Entry(wordPatch with{Box=b,Text="View settings"},true){HudFragment=word};
        require(KeepFragment(pending,word,f)&&ReferenceEquals(OnScreen(pending),word),
            "keep original verified word while a wider OCR phrase is translated");
        require(ReferenceEquals(RestoreFragment(pending,f),word)&&pending.HudFragment==null&&
            RestoreFragment(pending,f)==null,"failed wider HUD box returns its still verified painted word once");
        pending.HudFragment=word;
        pending.Delta=new Point(2,0);
        require(RestoreFragment(pending,f)==null,"a displaced phrase never pins the old HUD word");
        pending.Delta=Point.Empty;
        pending.Translation="Параметры вида";
        require(RestoreFragment(pending,f)==null,"a completed HUD phrase stays authoritative");
        require(!KeepFragment(pending,word,f)&&ReferenceEquals(OnScreen(pending),pending),
            "full translation replaces its fragment in a single paint");
        pending.Translation=null;
        f.Pixels[tiny.Y*f.W+tiny.X]=0xff8090;
        require(!KeepFragment(pending,word,f)&&RestoreFragment(pending,f)==null,"a changed glyph releases the previous HUD translation");
        require(HudInk(f,tiny,flat)!=key&&HudInk(f,tiny)==0,"narrow HUD requires every monochrome stroke");
        var padded=new Rectangle(b.Left,b.Top,b.Width,25);
        Array.Fill(f.Pixels,0x28364c);Paint(false);
        for(int y=12;y<20;y++)Array.Fill(f.Pixels,0x28364c,(b.Top+y)*f.W+b.Left,b.Width);
        require(HudInk(f,padded)!=0,"odd-height HUD permits one row of OCR rounding");
        Array.Fill(f.Pixels,0x28364c,(b.Top+11)*f.W+b.Left,b.Width);
        require(HudInk(f,padded)==0,"a sparse HUD cannot pass the odd-height rounding guard");
        Array.Fill(f.Pixels,0xffffff);
        require(HudInk(f,b,colour)==0,"a bright covering panel cannot pass the colour guard");
        require(HudInk(f,b)==0,"a bright blank scene cannot support a HUD label");
        Array.Fill(f.Pixels,0x28364c);Paint(false);
        for(int y=0;y<20;y++)for(int x=80;x<96;x++)
            if(x%8<2)f.Pixels[(y+b.Y)*f.W+b.X+x]=0xffffff;
        ulong mixedCode=HudAnchor(f,b,out var mixedMode,out var mixedPalette);
        require(mixedCode!=0&&mixedMode==ColourGlyphs&&mixedPalette.Secondary==0xffffff&&
            MatchHud(f,b,mixedMode,mixedPalette)==mixedCode,
            "a white value beside a long yellow HUD caption stays in the exact palette");
        f.Pixels[(b.Y+3)*f.W+b.X+81]=0x28364c;
        require(MatchHud(f,b,mixedMode,mixedPalette)!=mixedCode,
            "a change confined to the white suffix releases the old translation");
        var scene=new Frame(new Size(374,36));
        var cap=new Rectangle(20,6,334,24);
        int[] skies={0x55aaff,0x66ccff,0x99ccff,0xffffff,0x202a4a};
        void Caption(int bg,int first,int second,bool hole=false,bool fade=false,int cover=0,int patch=-1){
            Array.Fill(scene.Pixels,bg);
            if(patch>=0)
                for(int y=0;y<6;y++)for(int x=0;x<20;x++)
                    scene.Pixels[(cap.Y+2+y)*scene.W+cap.X+patch+x]=0x77bbff;
            for(int y=3;y<21;y++)for(int x=0;x<cap.Width;x++){
                if(x%8>=3||(hole&&y==9&&x>=48&&x<51))continue;
                bool even=((x/8)&1)==0;
                int ink=fade?(even?0x2a8080:0x80802a):(even?first:second);
                scene.Pixels[(cap.Y+y)*scene.W+cap.X+x]=ink;
            }
            if(cover==1)for(int y=8;y<20;y++)for(int x=60;x<160;x++)
                scene.Pixels[(cap.Y+y)*scene.W+cap.X+x]=0x4488ff;
            else if(cover==2)Array.Fill(scene.Pixels,0x4488ff);
        }
        Caption(0x55aaff,0x55ffff,0xffff55);
        ulong capCode=HudAnchor(scene,cap,out int capMode);
        require(capCode!=0&&capMode==ColourGlyphs&&HudInk(scene,cap,capMode)==capCode,
            "mixed cyan and yellow caption over bright sky uses exact solid-ink fallback");
        var capWord=new Entry(new LabelPatch(cap,"ClassiCube",Color.Cyan,[],[]),true){Painted=true};
        AnchorReviewedWord(capWord,scene);
        require(capWord.HudColor==ColourGlyphs&&PinnedInk(capWord,scene),
            "reviewed two-colour caption pins its exact multi-ink predicate");
        foreach(int sky in skies){
            Caption(sky,0x55ffff,0xffff55);
            require(HudInk(scene,cap,capMode)==capCode&&PinnedInk(capWord,scene),
                "mixed colour caption ignores a fluctuating bright sky behind it");
        }
        Caption(0x202a4a,0xff5555,0xffff55);
        ulong warm=HudAnchor(scene,cap,out int warmMode);
        Caption(0x99ccff,0xff5555,0xffff55);
        require(warm!=0&&warmMode==ColourGlyphs&&HudInk(scene,cap,warmMode)==warm&&HudAnchor(scene,cap,out _)==warm,
            "red and yellow caption stays anchored across a bright sky change");
        Caption(0x202a4a,0xffff55,0xffff55);
        ulong mono=HudAnchor(scene,cap,out int monoMode);
        bool monoDark=HudInk(scene,cap,monoMode)==mono;
        Caption(0x55aaff,0xffff55,0xffff55);
        bool monoSky=HudInk(scene,cap,monoMode)==mono;
        Caption(0x66ccff,0xffff55,0xffff55);
        require(mono!=0&&monoMode==ColourGlyphs&&monoDark&&monoSky&&HudInk(scene,cap,monoMode)==mono,
            "single saturated HUD colour survives bright sky and moving gaps");
        Caption(0x55aaff,0x55ffff,0xffff55);
        for(int y=3;y<21;y++)for(int x=0;x<3;x++)
            scene.Pixels[(cap.Y+y)*scene.W+cap.X+x]=0xffff55;
        require(!PinnedInk(capWord,scene)&&HudInk(scene,cap,capMode)!=capCode,
            "a recoloured character changes the exact colour-stroke shape");
        Caption(0x55aaff,0x55ffff,0xffff55,hole:true);
        require(!PinnedInk(capWord,scene)&&HudInk(scene,cap,capMode)!=capCode,
            "a missing colour stroke invalidates the multi-ink signature");
        Caption(0x55aaff,0x55ffff,0xffff55,fade:true);
        require(HudInk(scene,cap,capMode)==0&&HudAnchor(scene,cap,out _)==0,
            "faded colour glyphs cannot pass the solid-ink fallback");
        Caption(0x55aaff,0x55ffff,0xffff55,cover:1);
        require(!PinnedInk(capWord,scene)&&HudInk(scene,cap,capMode)!=capCode&&HudAnchor(scene,cap,out _)!=capCode,
            "a flat saturated overlay panel breaks the mixed caption signature");
        Caption(0x55aaff,0x55ffff,0xffff55,cover:2);
        require(HudAnchor(scene,cap,out _)==0&&HudInk(scene,cap,capMode)==0,
            "a full flat panel cannot masquerade as solid ink");
        Array.Fill(scene.Pixels,0xffffff);
        require(HudAnchor(scene,cap,out _)==0,"a blank white panel cannot masquerade as colour glyphs");
        Caption(0x55aaff,0x55ffff,0xffff55,patch:0);
        require(HudInk(scene,cap,capMode)==capCode&&PinnedInk(capWord,scene),
            "a small moving saturated background block stays outside the ink palette");
        Caption(0x55aaff,0x55ffff,0xffff55,patch:280);
        require(HudInk(scene,cap,capMode)==capCode,
            "distracting blocks at another position do not alter the selected colours");
        for(int i=0;i<scene.Pixels.Length;i++){
            int k=(i%scene.W)%5;
            scene.Pixels[i]=k==0?0x55aaff:k==1?0x66ccff:k==2?0x99eeff:k==3?0xff55ff:0x55ff55;
        }
        require(HudAnchor(scene,cap,out _)==0,
            "ambiguous saturated background stripes cannot anchor as HUD ink");
        Caption(0x55aaff,0x55ffff,0xffff55,patch:280);
        var watch=System.Diagnostics.Stopwatch.StartNew();
        bool stable=true;
        for(int i=0;i<256;i++)stable&=PinnedInk(capWord,scene);
        watch.Stop();
        require(stable&&watch.ElapsedMilliseconds<2000,
            "exact colour fallback stays bounded across repeated frame checks");
    }
}
