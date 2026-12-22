from pathlib import Path
import sys
repo = Path(__file__).resolve().parents[1]
src = (repo / 'Jellyfin.Plugin.TinyOnlineSourceJelly/Configuration/configPage.html').read_text(encoding='utf-8')
assert '$'+'{' not in src
end="                page.addEventListener(\"pageshow\", function () {"
assert end in src
src=src.replace(end,"""                window.uiFixture = {
                    renderProgress, bindEvents, collectFormIntoConfig, stopPolling, loadConfig, renderSources,
                    config: () => currentConfig
                };
""" + end,1)
a=r'''<script>
const $ = id => document.getElementById(id);
let fakeNow=10000;
Object.defineProperty(performance,"now",{value:()=>fakeNow});
const src={Id:"dr' onmouseenter='x", Name:"DR <b>Nord</b>", Url:"https://dr.dk/drtv", Provider:"drtv",
Enabled:true, ValidCount:4791, DrmCount:1137, MissingLinkCount:2, UnavailableCount:1139,
InvalidCount:1, InvalidDetails:["Faktisk 500"], SkipDetails:["Film (45): DRM"], CatalogWarning:"Forældet liste 404"};
let latestConfig={Sources:[src],WorkerCount:7,WorkerMode:"auto",CatalogIntervalHours:4,LastFullUtc:"2026-12-01T10:00:00Z",LastCatalogAttemptUtc:"2026-12-22T13:00:00Z"};
let calls=[], finishControl;
window.ApiClient={
    getPluginConfiguration:async()=>structuredClone(latestConfig),
    getUrl:x=>x,
    ajax: options=>{
        if (!options.url.startsWith("TinyOnlineSource/Control/")) return Promise.resolve({});
        calls.push([options.type,options.url]);
        return new Promise(resolve=>{finishControl=resolve;});
    }
};
window.Dashboard={showLoadingMsg(){},hideLoadingMsg(){}};
const check=(condition, message)=>{if(!condition) throw Error(message)};
const nextFrame=()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
const settle=async()=>{await Promise.resolve();await Promise.resolve();};
async function validate(){
    const view=window.uiFixture;
    view.bindEvents();
    await view.loadConfig(false);
    view.stopPolling();
    check($("tsjNextScan").textContent.includes("katalogforsøg") && $("tsjNextScan").textContent.includes("22.") && !$("tsjNextScan").textContent.includes("01.12"),"next scan bases on last attempt");
    check($("tsjWorkerMode").value==="auto" && $("tsjManualWorkers").hidden,"load auto profile");
    $("tsjWorkerMode").value="manual";$("tsjWorkerMode").dispatchEvent(new Event("change"));
    check(!$("tsjManualWorkers").hidden && $("tsjWorkers").value==="7","load exact old manual 7");
    $("tsjWorkers").value="16";view.collectFormIntoConfig();
    check(view.config().WorkerMode==="manual"&&view.config().WorkerCount===16,"save manual 16");
    check(!$("tsjSourcesList").innerHTML.includes("<b>Nord</b></b>"),"source markup escaped");
    const log=$("tsjSourcesList").querySelector(".tsj-err-export");
    check(log.dataset.id===src.Id && !log.hasAttribute("onmouseenter"),"source ID escaped in attribute");
    let captured;
    URL.createObjectURL=blob=>{captured=blob;return "blob:fixture"};
    HTMLAnchorElement.prototype.click=function(){};
    log.click();
    const parsed=JSON.parse(await captured.text());
    check(parsed.drmCount===1137&&parsed.unavailableCount===1139&&parsed.errors.length===1&&parsed.skipped.length===1,"full log categories");

    const snapshot={isRunning:true, hasCatalogCounts:true, catalogFound:5932, catalogProcessed:5928,
        catalogValid:4791, catalogDrm:1137, catalogMissingLink:0, catalogUnavailable:1137, catalogFailed:0,
        currentSourceName:"DR TV", currentSourceIndex:1, totalSources:1, startedUtc:"a", phase:"Metadata",
        workers:["Metadata · <img src=x>","","Stream · T"], writerActivity:"Skriver beskrivelse",
        writerEvents:["09:45:00 Billede hentet"], workerLimit:3, queuedFiles:14, serverLogicalCpus:6,
        processCpuPercent:11.2, processMemoryMb:123, recentSkipped:["DRM"], recentErrors:[],
        workerLastActivities:["","Gemte stream · Sidste titel",""], writerLastActivity:"Gemte undertekst · Kort job",
        canPause:true, canResume:false, canStop:true};
    view.renderProgress(snapshot);
    check($("tsjProgressPanel").dataset.work==="writer","animates with actual work");
    const wave=document.querySelector(".waves"), reduce=matchMedia("(prefers-reduced-motion: reduce)").matches;
    check(getComputedStyle(wave).animationName===(reduce ? "none" : "tsjWorkWave"),"waves CSS honors reduced motion");
    if (reduce) {
        check(getComputedStyle($("tsjMotionPreference")).display!=="none","reduced-motion setting visible");
        $("tsjMotionToggle").click();
        check(getComputedStyle(wave).animationName==="tsjWorkWave" && $("tsjMotionToggle").getAttribute("aria-pressed")==="true","explicit page opt-in animates");
        $("tsjMotionToggle").click();
        check(getComputedStyle(wave).animationName==="none","toggle restores reduced motion");
    }
    if (!reduce) {
        await nextFrame();
        const animation=wave.getAnimations()[0], t1=animation.currentTime;
        const transform1=getComputedStyle(wave).transform;
        view.renderProgress(snapshot);
        await nextFrame();
        check(wave.getAnimations()[0]===animation && animation.currentTime>t1 &&
            getComputedStyle(wave).transform!==transform1, "wave visibly advances without restarting at identical poll");
        const slow=animation.playbackRate;
        view.renderProgress({...snapshot, workers:Array.from({length:16},(_,i)=>"Stream · Titel "+i), workerLimit:16});
        await nextFrame();
        check(wave.getAnimations()[0]===animation && animation.playbackRate>slow+.5,
            "actual playback rate rises while retaining the same animation timeline");
        view.renderProgress(snapshot);
    }
    check($("tsjWorkerSummary").textContent.includes("2/3"),"active workers truthful");
    check($("tsjWriterStatus").textContent.includes("Skriver beskrivelse") && $("tsjWriterStatus").parentElement===$("tsjWorkerList"),"writer operation inside visible grid");
    check($("tsjWorkerList").children.length===4 && $("tsjWorkerList").children[1].textContent.includes("Sidste titel"),
        "all title cards visible including idle worker's last operation");
    check($("tsjWorkerList").children[2].querySelector(".tsjWorkerOperation").textContent==="Stream" &&
        $("tsjWorkerList").children[2].querySelector(".tsjWorkerTitle").textContent==="T","operation and title in same card");
    check($("tsjWriterHistoryList").textContent.includes("Billede hentet"),"writer history");
    check(!$("tsjWorkerList").querySelector("img"),"worker strings display without HTML");
    check($("tsjProgressDrm").textContent===Number(1137).toLocaleString("da-DK")&&$("tsjProgressInvalid").textContent==="0","separate DRM vs errors");
    check($("tsjServerMetrics").textContent.includes("11,2")&&$("tsjServerMetrics").textContent.includes("123 MB"),"server process metrics");
    check($("tsjProgressErrors").hidden&&!$("tsjProgressSkipped").hidden,"separate live lists");
    check($("tsjOutcomeBar").children.length===2,"distribution contains only measured categories");
    fakeNow+=1000;
    view.renderProgress({...snapshot,catalogProcessed:5929,catalogValid:4792});
    fakeNow+=1000;
    view.renderProgress({...snapshot,catalogProcessed:5931,catalogValid:4794});
    check($("tsjRateLine").getAttribute("points").split(" ").length===2 && $("tsjRateLabel").textContent.includes("120"),"calculated rate, no fake observations");
    view.renderProgress({...snapshot,workers:["","",""],writerActivity:"Venter på titler",queuedFiles:0,libraryScanPercent:null});
    check(!("work" in $("tsjProgressPanel").dataset),"idle writer must not animate");
    view.renderProgress({...snapshot,partialSyncScheduled:true});
    check(!("work" in $("tsjProgressPanel").dataset),"waves stop while waiting");
    view.renderProgress({...snapshot,hasCompleted:true,isRunning:false,hasWarnings:true,catalogWarning:"Forældet katalogliste 404"});
    check($("tsjProgressState").textContent==="Færdig med bemærkning" && !("work" in $("tsjProgressPanel").dataset),"complete with advisory");
    check(!$("tsjWorkerPanel").hidden && $("tsjWriterStatus").textContent.includes("Senest:") &&
        $("tsjWriterHistoryList").children.length===1,"worker cards and writer history after completion");
    view.renderProgress({...snapshot,currentSourceIndex:2,catalogProcessed:130,catalogValid:130});
    check($("tsjRateLine").getAttribute("points")==="","reset throughput when source changes");
    view.renderProgress(snapshot);
    check(!$("tsjSyncControls").hidden && !$("tsjPauseBtn").disabled && !$("tsjStopBtn").disabled,"active controls available");
    $("tsjPauseBtn").click();
    check(calls.length===1 && calls[0].join(" ")==="POST TinyOnlineSource/Control/pause","pause posts correct endpoint");
    check($("tsjPauseBtn").disabled && $("tsjStopBtn").disabled && $("tsjProgressState").textContent==="Kører","disable outstanding request without fake pause");
    finishControl({Success:true,Message:"Anmodet"});await settle();
    check($("tsjPauseBtn").disabled && $("tsjProgressState").textContent==="Kører","POST ack alone does not claim pause");
    view.renderProgress({...snapshot,pauseRequested:true,canPause:false,canResume:true});
    check($("tsjProgressState").textContent==="Pause anmodet" && !$("tsjResumeBtn").disabled,"server acknowledges pending pause only");
    view.renderProgress({...snapshot,isPaused:true,pauseRequested:true,canPause:false,canResume:true});
    check($("tsjProgressState").textContent==="På pause"&&!$("tsjResumeBtn").disabled&&!("work" in $("tsjProgressPanel").dataset),"real pause shown and motion stopped");
    $("tsjResumeBtn").click();
    check(calls[1].join(" ")==="POST TinyOnlineSource/Control/resume","resume posts correct endpoint");
    finishControl({success:true});await settle();
    check($("tsjProgressState").textContent==="På pause"&&$("tsjResumeBtn").disabled,"resume waits for actual server status");
    view.renderProgress(snapshot);
    check($("tsjProgressState").textContent==="Kører" && !$("tsjStopBtn").disabled,"resume verified, stop unlocked");
    $("tsjStopBtn").click();
    check(calls[2].join(" ")==="POST TinyOnlineSource/Control/stop","stop posts correct endpoint");
    finishControl({Success:true});await settle();
    check($("tsjProgressState").textContent==="Kører","stop POST ack does not claim stopped");
    view.renderProgress({...snapshot, stopRequested:true,canStop:false,canPause:false});
    check($("tsjProgressState").textContent==="Stop anmodet","request vs completed stop");
    view.renderProgress({...snapshot,isRunning:false,isStopped:true,hasCompleted:true,canStop:false,canPause:false});
    check($("tsjProgressState").textContent==="Stoppet"&&$("tsjSyncControls").hidden&&!("work" in $("tsjProgressPanel").dataset),"server confirms stopped");
    view.renderProgress(snapshot);
    $("tsjPauseBtn").click();
    finishControl({Success:false,Message:"Dette arbejde kan ikke pauses."});await settle();
    check($("tsjProgressState").textContent==="Kører" && $("tsjSyncControlStatus").hasAttribute("data-error") &&
        $("tsjSyncControlStatus").textContent.includes("kan ikke pauses"),"rejected control does not alter operation");
    const pendingRetry={...snapshot,isRunning:false,hasCompleted:true,partialSyncScheduled:true,isPaused:true,pauseRequested:true,
        canPause:false,canResume:true,canStop:true};
    view.renderProgress(pendingRetry);
    $("tsjResumeBtn").click();
    check(calls[4].join(" ")==="POST TinyOnlineSource/Control/resume","paused retry can be resumed");
    finishControl({Success:true});await settle();
    check($("tsjProgressState").textContent==="På pause"&&$("tsjResumeBtn").disabled,"paused retry waits for real confirmation");
    view.renderProgress({...pendingRetry,isPaused:false,pauseRequested:false,canPause:true,canResume:false});
    check($("tsjProgressState").textContent==="Venter på næste batch"&&!$("tsjStopBtn").disabled,
        "resumed delayed retry acknowledged without a running worker");
    view.stopPolling();
    check(!("work" in $("tsjProgressPanel").dataset),"stop waves when polling ends");
    if (matchMedia("(max-width: 590px)").matches)
        check(document.documentElement.scrollWidth <= window.innerWidth, "no horizontal mobile overflow");
    document.body.dataset.fixture="PASS";
}
validate().catch(error=>{document.body.dataset.fixture="FAIL "+error.message});
</script>'''
Path(sys.argv[1]).write_text(src.replace('</body>', a + '</body>'), encoding='utf-8')
