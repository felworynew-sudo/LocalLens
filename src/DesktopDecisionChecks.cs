using System;
using System.Drawing;

namespace LocalLens;

// Executable checks for the pure retained-mode decision helper used by Poll.
internal static class DesktopDecisionChecks
{
    internal static void Run(Action<bool,string> check)
    {
        if(check==null)return;
        check(!DesktopReader.ColdRefreshDue(359,0,false)&&DesktopReader.ColdRefreshDue(360,0,false)&&
            !DesktopReader.ColdRefreshDue(442,401,true)&&DesktopReader.ColdRefreshDue(443,401,true)&&
            !DesktopReader.ColdRefreshDue(2100,2001,true)&&DesktopReader.ColdRefreshDue(2101,2001,true)&&
            !DesktopReader.ColdRefreshDue(DesktopReader.StartupLimitMs+1,0,true),
            "visible game ink has bounded fallback samples only during initial driver creation");

        check(DesktopReader.Decide(new DesktopProbe(2))==DesktopMove.Fresh,
            "ready: recent completion with fresh DXGI stamp presents a fresh frame");

        check(DesktopReader.Decide(new DesktopProbe(2,completedAgeMs:DesktopReader.ReadyLateMs))==DesktopMove.Fresh&&
            DesktopReader.Decide(new DesktopProbe(2,completedAgeMs:DesktopReader.ReadyLateMs+1))==DesktopMove.Resubmit,
            "late: completion age over 60 ms is discarded and resubmitted; boundary stays usable");

        check(DesktopReader.Decide(new DesktopProbe(1,elapsedMs:DesktopReader.RetryBudgetMs,cycleMs:DesktopReader.RetryBudgetMs))==DesktopMove.Wait&&
            DesktopReader.Decide(new DesktopProbe(1,elapsedMs:DesktopReader.RetryBudgetMs+1,cycleMs:DesktopReader.RetryBudgetMs+1))==DesktopMove.Failed,
            "hung: in-flight request beyond the retry budget fails explicitly for disposal");
        check(DesktopReader.Decide(new DesktopProbe(1,warm:false,elapsedMs:200))==DesktopMove.Wait&&
            DesktopReader.Decide(new DesktopProbe(1,warm:false,elapsedMs:903))==DesktopMove.Resync&&
            DesktopReader.Decide(new DesktopProbe(1,warm:false,elapsedMs:2960))==DesktopMove.Resync&&
            DesktopReader.Decide(new DesktopProbe(1,warm:true,elapsedMs:903))==DesktopMove.Failed&&
            DesktopReader.Decide(new DesktopProbe(1,warm:false,elapsedMs:DesktopReader.StartupLimitMs+1))==DesktopMove.Failed,
            "slow initial device creation gets bounded resync without extending the active driver timeout");

        check(DesktopReader.Decide(new DesktopProbe(2,boundsMatch:false))==DesktopMove.Resubmit&&
            DesktopReader.Decide(new DesktopProbe(2,boundsMatch:false,result:0))==DesktopMove.Resubmit&&
            DesktopReader.Decide(new DesktopProbe(2,abandoned:true))==DesktopMove.Resubmit,
            "changed bounds or discarded request never paint or return Unchanged");

        check(DesktopReader.Decide(new DesktopProbe(2,stampAgeMs:DesktopReader.StampFreshMs))==DesktopMove.Fresh&&
            DesktopReader.Decide(new DesktopProbe(2,stampAgeMs:DesktopReader.StampFreshMs+1))==DesktopMove.Resubmit&&
            DesktopReader.Decide(new DesktopProbe(2,stampValid:false))==DesktopMove.Resubmit,
            "stale: old or missing LastPresentTime forces a fresh DXGI frame");

        check(DesktopReader.Decide(new DesktopProbe(0,warm:false))==DesktopMove.Start&&
            DesktopReader.Decide(new DesktopProbe(0,warm:true))==DesktopMove.Start&&
            DesktopReader.Decide(new DesktopProbe(2,warm:false,result:0))==DesktopMove.Refetch&&
            DesktopReader.Decide(new DesktopProbe(2,warm:false,result:1))==DesktopMove.Refetch,
            "first use: cold retained poll starts warming; init frame refetches without GDI");

        check(DesktopReader.Decide(new DesktopProbe(2,result:0))==DesktopMove.Unchanged&&
            DesktopReader.Decide(new DesktopProbe(2,result:0,completedAgeMs:DesktopReader.ReadyLateMs+1))==DesktopMove.Resubmit&&
            DesktopReader.Decide(new DesktopProbe(2,result:0,needContent:true))==DesktopMove.Resubmit,
            "no-update: real idle stays Unchanged, late or skipped fresh content forces refetch");

        check(DesktopReader.Decide(new DesktopProbe(2,result:-1))==DesktopMove.Failed&&
            DesktopReader.Decide(new DesktopProbe(2,stampAgeMs:DesktopReader.StampFreshMs+1,rejects:DesktopReader.StaleLimit-1))==DesktopMove.Resync&&
            DesktopReader.Decide(new DesktopProbe(2,stampAgeMs:DesktopReader.StampFreshMs+1,rejects:1,cycleMs:DesktopReader.RetryBudgetMs+1))==DesktopMove.Resync&&
            DesktopReader.Decide(new DesktopProbe(1,elapsedMs:10,cycleMs:DesktopReader.RetryBudgetMs+1,rejects:1))==DesktopMove.Wait,
            "only a fatal read or a stuck request disables the device; stale completions resync once");
        check(DesktopReader.Decide(new DesktopProbe(2,result:0,needContent:true,rejects:2))==DesktopMove.Resync&&
            DesktopReader.Decide(new DesktopProbe(2,rejects:2,cycleMs:DesktopReader.RetryBudgetMs+1))==DesktopMove.Fresh,
            "no update after missed present resyncs once; fresh content wins even after a slow retry");

        check(DesktopReader.WaitBudget(false,true,false,true)==0&&
            DesktopReader.WaitBudget(true,false,false,true)==0&&
            DesktopReader.WaitBudget(true,true,false,false)==12&&
            DesktopReader.WaitBudget(true,true,true,true)==DesktopReader.ConfirmWaitMs&&
            DesktopReader.WaitBudget(true,true,false,true) is >12 and <=33&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(waitMs:(int)DesktopReader.CameraWaitMs)),
            "only a camera follow gets a longer read and cannot confirm a discarded frame");

        check(DesktopReader.CanConfirm(new DesktopConfirmProbe(phase:2))&&
            DesktopReader.CanConfirm(new DesktopConfirmProbe(completedAgeMs:DesktopReader.ConfirmReadyMs,
                savedStampAgeMs:DesktopReader.ConfirmStampMs)),
            "confirm: real recent 12 ms WAIT_TIMEOUT with fresh saved stamp accepts the saved same-area frame");

        check(!DesktopReader.CanConfirm(new DesktopConfirmProbe(completedAgeMs:DesktopReader.ConfirmReadyMs+1))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(savedStampAgeMs:DesktopReader.ConfirmStampMs+1))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(waitMs:0))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(waitMs:11))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(waitMs:DesktopReader.ConfirmWaitMs+1))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(savedStampAgeMs:-1))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(completedAgeMs:-1)),
            "confirm: late completions, over-age stamps, missing 12 ms wait and negative ages fail closed");

        check(!DesktopReader.CanConfirm(new DesktopConfirmProbe(timedOut:false,result:0))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(timedOut:true,result:1))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(timedOut:false,result:-1))&&
            DesktopReader.Decide(new DesktopProbe(2,result:1))==DesktopMove.Fresh&&
            DesktopReader.Decide(new DesktopProbe(2,result:0,needContent:true))==DesktopMove.Resubmit,
            "confirm: mouse-only notifications never confirm; a genuine fresh result still wins normally");

        check(!DesktopReader.CanConfirm(new DesktopConfirmProbe(boundsMatch:false))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(areaMatch:false))&&
            DesktopReader.CanConfirm(new DesktopConfirmProbe(moving:true,savedStampAgeMs:180))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(moving:true,savedStampAgeMs:181))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(abandoned:true))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(savedValid:false)),
            "confirm: moved, changed-bounds, discarded or invalidated saved frames are rejected");

        check(!DesktopReader.CanConfirm(new DesktopConfirmProbe(warm:false))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(disabled:true))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(retained:false))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(needContent:false))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(phase:DesktopReader.Waiting))&&
            DesktopReader.CanConfirm(new DesktopConfirmProbe(rejects:DesktopReader.StaleLimit-2,
                cycleMs:DesktopReader.RetryBudgetMs))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(rejects:DesktopReader.StaleLimit-1))&&
            !DesktopReader.CanConfirm(new DesktopConfirmProbe(cycleMs:DesktopReader.RetryBudgetMs+1)),
            "confirm: warming, failed, legacy, skipped-content and stale-cap states stay bounded");

        var area=new Rectangle(10,20,320,180);
        check(!DesktopReader.Expired(65,area,area)&&DesktopReader.Expired(66,area,area)&&
            DesktopReader.Expired(1,area,new Rectangle(11,20,320,180)),
            "legacy Expired helper stays at 65 ms and rejects changed bounds");
    }
}
