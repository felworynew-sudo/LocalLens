namespace LocalLens;

internal sealed partial class Live
{
    sealed record ParagraphWork(Paragraphs.Block Block,Paragraphs.Row[] Rows,ReviewItem[] Items);
    // Geometry and foreground colour are from the same frame as the text. Recheck
    // all anchors before committing any of the translated rows.
    void PlanParagraphs(long now,bool canRun=true){
        if(active.Count<2||active.Count>160)return;
        List<Paragraphs.Row>? rows=null;
        foreach(var e in active){
            if(e.ParagraphChecked||!e.Painted||e.Hidden||e.Previous!=null||e.Original.Plane!=null||
               e.Translation==null||now-Math.Max(e.Ready,e.LastMovedAt)<220)continue;
            string text=e.Source.Text;
            if(!ReviewRules.Prose(text)||lex.InDictionary(text))continue;
            (rows??=new()).Add(new(e.Id,text,CurrentBox(e),e.Original.Foreground.ToArgb()&0xffffff));
        }
        if(rows==null||rows.Count<2)return;
        foreach(var block in Paragraphs.Group(rows)){
            if(block.Ids.Length is <2 or >4||block.Source.Length>300)continue;
            var ordered=block.Ids.Select(id=>rows.First(r=>r.Id==id)).ToArray();
            var items=ordered.Select(r=>{
                var e=active.First(t=>t.Id==r.Id);
                return new ReviewItem(e,e.Original,e.Delta,false);
            }).ToArray();
            var job=items[0] with{ Context=new ParagraphWork(block,ordered,items) };
            if(!canRun){
                if(lex.Translate(block.Source) is not string ready)continue;
                reviewAnswers.Enqueue(new ReviewAnswer(job,ready));
                RequestTick();
            }else reviewQueue.Enqueue(job);
            // One bounded paragraph ahead. A scroll can supersede it at any time.
            break;
        }
    }

    // A short final line may use the empty part of its own column. Stop at
    // controls, high-contrast ink and even single-pixel vertical separators.
    internal static int FreeTail(Frame frame,Rectangle last,int previousRight,int foreground){
        if(last.Width<32||last.Height is <8 or >42||last.Top<1||last.Bottom>=frame.H||
           last.Right<1||last.Right>=frame.W)return 0;
        int stop=Math.Min(Math.Min(previousRight,frame.W-1),last.Right+Math.Min(256,last.Width));
        if(stop-last.Right<last.Height)return 0;
        int y0=last.Top-1,y1=last.Bottom+1;
        int x=last.Right+1,refBg=frame.At(x,y0);
        if(Frame.Diff(refBg,foreground)<80)return 0;
        for(;x<stop;x++){
            for(int y=y0;y<y1;y++){
                int rgb=frame.At(x,y);
                if(Frame.Diff(rgb,refBg)>52||Frame.Diff(rgb,foreground)<65||
                   (x>last.Right+1&&Frame.Diff(frame.At(x-1,y),rgb)>24)||
                   (y>y0&&Frame.Diff(frame.At(x,y-1),rgb)>24))
                    return Math.Max(0,x-last.Right-Math.Max(5,last.Height/2));
            }
        }
        return Math.Max(0,x-last.Right-3);
    }

    void CommitParagraph(ParagraphWork work,string translation,Frame frame,long now){
        var items=work.Items;
        if(!items.All(it=>StillHere(it,frame)&&ReferenceEquals(it.Line.Original,it.Patch)&&
           it.Line.Previous==null&&it.Line.Painted&&it.Line.Translation!=null&&
           !lex.InDictionary(it.Line.Source.Text)))return;
        foreach(var it in items)it.Line.ParagraphChecked=true;
        var last=work.Rows[^1];
        int extra=0;
        if(items[^1].Patch.Layout.SolidGuard==0&&work.Rows.All(r=>Math.Abs(r.Box.Left-last.Box.Left)<=4)){
            int stop=work.Rows.Max(r=>r.Box.Right);
            foreach(var e in active){
                if(e.Hidden||e==items[^1].Line)continue;
                var b=e.Original.Layout.Bounds(CurrentBox(e));
                if(b.Top<last.Box.Bottom&&b.Bottom>last.Box.Top&&b.Right>last.Box.Right)
                    stop=Math.Min(stop,b.Left-4);
            }
            extra=FreeTail(frame,last.Box,stop,last.Ink);
            if(extra<last.Box.Height)extra=0;
        }
        var translated=Paragraphs.Reflow(work.Block.Source,translation,work.Rows,extra);
        if(translated==null&&extra>0){
            extra=0;translated=Paragraphs.Reflow(work.Block.Source,translation,work.Rows);
        }
        if(translated==null||translated.Length!=items.Length)return;
        LabelPatch[] tilesToShow=new LabelPatch[items.Length];
        for(int i=0;i<items.Length;i++){
            var it=items[i];
            var next=it.Patch with{};
            if(extra>0){
                var room=next.Layout;
                int right=i==items.Length-1?Math.Max(room.Right,extra):room.Right;
                // Preserve the left margin and use the same nominal size for
                // the entire paragraph, even across a decorative first letter.
                next=next with{
                    Layout=room with{Anchor=-1,Right=right},
                    MenuEm=last.Box.Height*1.10f
                };
            }
            string line=translated[i];
            if(string.IsNullOrWhiteSpace(line)||line.Length>220||
               SourceLanguage.CountCyrillic(line)==0||
               (long)line.Length*100>Math.Max(25,it.Patch.Text.Length)*185L)return;
            var target=next.Layout.Bounds(next.Box);
            target.Offset(it.Delta);
            if(active.Exists(t=>t!=it.Line&&!t.Hidden&&target.IntersectsWith(CurrentBox(t))))return;
            if(!tiles.Prepare(area.Size,next,line,it.Delta,out _,out _,out _))return;
            tilesToShow[i]=next;
        }
        for(int i=0;i<items.Length;i++){
            var it=items[i];
            var e=it.Line;
            e.Reviewed=true;
            if(e.Translation==translated[i])continue;
            BeginChange(e,now);
            e.Original=tilesToShow[i];
            e.Source=Motion.ShiftX(e.Original,e.Delta.X);
            e.Translation=translated[i];
            e.Refined=true;e.Ready=now-140;e.Candidate=e.Preview=null;
            e.RecheckRoom=false;
            visibleDirty=true;
        }
        Diag.Event("review_paragraph",("lines",items.Length));
    }
}
