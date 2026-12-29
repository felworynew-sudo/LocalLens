namespace LocalLens;

internal static partial class SignFlow
{
    // Remove a small detached glare in the search margin before fitting.
    // Never cut through the predicted text envelope, accept a prefix, or
    // change the original mask. Full symmetric shape validation still follows.
    internal static void TrimGlare(ReadOnlySpan<int> counts, int expectedStart,
        int expectedLength, ref int first, ref int last)
    {
        if(first<0 || last>=counts.Length || first>=last || expectedLength<10)return;
        int expectedEnd=expectedStart+expectedLength-1;
        int gap=Math.Clamp(expectedLength/36,6,14);
        int band=Math.Clamp(expectedLength/25,3,10);
        int lo=first,hi=last;
        if(first+gap<expectedStart){
            int seen=0,end=first;
            for(int i=first;i<=last;i++){
                if(counts[i]==0)continue;
                if(i-end>gap && i>=expectedStart-band && i<=expectedStart+band && seen<=24){lo=i;break;}
                if(i>=expectedStart-band)break;
                seen+=counts[i];end=i;
            }
        }
        if(last-gap>expectedEnd){
            int seen=0,end=last;
            for(int i=last;i>=lo;i--){
                if(counts[i]==0)continue;
                if(end-i>gap && i<=expectedEnd+band && i>=expectedEnd-band && seen<=24){hi=i;break;}
                if(i<=expectedEnd+band)break;
                seen+=counts[i];end=i;
            }
        }
        if((hi-lo+1)*100>=expectedLength*87){first=lo;last=hi;}
    }

    // A foreshortened line can move by different amounts at its centre and
    // ends. Register the whole line before attempting local anchor matching.
    // Neither fitted borders nor colour alone are sufficient to accept it.
    static bool ProjectIsolatedLine(LabelPatch src, Frame f, Point previous, Point velocity,out LabelPatch result)
    {
        result=null!;
        if(src.Plane is not {} a)return false;
        var b=src.Box;
        b.Offset(previous.X+Math.Clamp(velocity.X,-96,96),previous.Y+Math.Clamp(velocity.Y,-96,96));
        var predicted=b;
        int fg=src.Foreground.ToArgb()&0xffffff;
        b.Inflate(Math.Clamp(b.Width/9,16,56),Math.Clamp(b.Height/3,14,40));
        b.Intersect(new Rectangle(0,0,f.W,f.H));
        if(b.IsEmpty || b.Width<=0 || b.Height<=0 || b.Width>1412 || b.Height>260)return false;
        Span<int> column=stackalloc int[b.Width];
        Span<int> rowCount=stackalloc int[b.Height];
        column.Clear();rowCount.Clear();
        int x0=b.Right,x1=-1,y0=b.Bottom,y1=-1;
        for(int y=b.Top;y<b.Bottom;y++){
            int row=y*f.W;
            for(int x=b.Left;x<b.Right;x++){
                if(Frame.Diff(f.Pixels[row+x]&0xffffff,fg)>40)continue;
                x0=Math.Min(x0,x);x1=Math.Max(x1,x);y0=Math.Min(y0,y);y1=y;
                column[x-b.Left]++;rowCount[y-b.Top]++;
            }
        }
        if(x1<0||y1<0)return false;
        x0-=b.Left;x1-=b.Left;y0-=b.Top;y1-=b.Top;
        TrimGlare(column,predicted.Left-b.Left,predicted.Width,ref x0,ref x1);
        TrimGlare(rowCount,predicted.Top-b.Top,predicted.Height,ref y0,ref y1);
        x0+=b.Left;x1+=b.Left;y0+=b.Top;y1+=b.Top;
        int w=src.Box.Width,h=src.Box.Height;
        if(x1-x0<w*.78||x1-x0>w*1.22||y1-y0<h*.57||y1-y0>h*1.55)return false;
        var region=Rectangle.FromLTRB(x0-3,y0-3,x1+4,y1+4);
        if(region.Left<0||region.Top<0||region.Right>f.W||region.Bottom>f.H)return false;
        var dst=LabelPatch.Extract(f,region,src.Text,false)?.WithPlane(f);
        if(dst?.Plane is not {} z||Frame.Diff(dst.Foreground.ToArgb()&0xffffff,fg)>50)return false;
        var box=dst.Box;
        if(box.Width>w*1.25||box.Width<w*.75||dst.Mask.Length<src.Mask.Length*.52||
            dst.Mask.Length>src.Mask.Length*1.72)return false;
        double hw=w*.5,hh=h*.5;
        var p=new Place(src.Box.X+hw,src.Box.Y+hh,hw,hh,box.X+box.Width*.5,box.Y+box.Height*.5);
        double al=(a.TopLeft.Y+a.BottomLeft.Y)*.5-hh,ar=(a.TopRight.Y+a.BottomRight.Y)*.5-hh;
        double zl=(z.TopLeft.Y+z.BottomLeft.Y-box.Height)*.5,zr=(z.TopRight.Y+z.BottomRight.Y-box.Height)*.5;
        double left=(z.BottomLeft.Y-z.TopLeft.Y)/(a.BottomLeft.Y-a.TopLeft.Y);
        double right=(z.BottomRight.Y-z.TopRight.Y)/(a.BottomRight.Y-a.TopRight.Y);
        if(left<.55||right<.55||left>1.6||right>1.6)return false;
        // On the normalized interval [-1,+1], (u+k)/(1+ku) fixes both
        // endpoints. Estimate k by matching the full column-ink profiles.
        var cols=new int[w];var target=new int[box.Width];
        foreach(var m in src.Mask)cols[m.X-src.Box.X]++;
        foreach(var m in dst.Mask)target[m.X-box.X]++;
        double best=double.MaxValue,k=0;
        double limit=Math.Min(.28,Math.Max(.14,Math.Abs((left-right)/(left+right))+.07));
        for(int j=-56;j<=56;j++){
            double g=j*limit/56,sum=0;
            for(int i=1;i<w-1;i+=2){
                double u=(i+.5)/hw-1,denom=1+u*g;
                int idx=Math.Clamp((int)(((u+g)/denom+1)*box.Width*.5),0,box.Width-1);
                sum+=Math.Min(h*.45,Math.Abs(cols[i]*(left*(1-g)+right*(1+g))*.5/denom-target[idx]));
            }
            if(sum<best){best=sum;k=g;}
        }
        double ey=(left*(1-k)+right*(1+k))*.5;
        double l=(zl*(1-k)-ey*al)/hh,r=(zr*(1+k)-ey*ar)/hh;
        double sx=(double)box.Width/w;
        var grid=InkGrid.Build(src.Box,src.Mask);
        foreach(double shear in new double[]{0,-.055,.055,-.11,.11}){
            double skew=shear*hh/hw;
            var model=new Model(sx-skew*(ar-al)/(2*hh),skew,sx*k-skew*(ar+al)/(2*hh),
                (r-l)*.5,ey,(l+r)*.5,k,0);
            if(!model.IsSane()||!Validate(src,f,dst,model,p,grid,fg))continue;
            result=dst with{FontHint=src.FontHint,Bold=src.Bold};
            return true;
        }
        return false;
    }
}
