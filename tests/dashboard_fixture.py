from pathlib import Path
import sys
repo = Path(__file__).resolve().parents[1]
src = (repo / 'Jellyfin.Plugin.TinyOnlineSourceJelly/Configuration/configPage.html').read_text(encoding='utf-8')
assert '$'+'{' not in src
end="                page.addEventListener(\"pageshow\", function () {"
assert end in src
src=src.replace(end,"""                window.uiFixture = {
                    renderProgress, bindEvents, collectFormIntoConfig, stopPolling, loadConfig, renderSources,
                    waveActions,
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
    check($("tsjExportWorkerMode").value==="manual" && $("tsjExportWorkers").value==="2","older configuration defaults to two manual export slots");
    latestConfig={...latestConfig,WorkerMode:"manual",WorkerCount:12,ExportWorkerMode:"auto",ExportWorkerCount:4};
    await view.loadConfig(false);
    view.stopPolling();
    check($("tsjExportWorkerMode").value==="auto" && $("tsjManualExportWorkers").hidden,"load export auto independently");
    $("tsjExportWorkerMode").value="manual";$("tsjExportWorkerMode").dispatchEvent(new Event("change"));
    check(!$("tsjManualExportWorkers").hidden && $("tsjExportWorkers").value==="4","restore manual 4");
    view.collectFormIntoConfig();
    check(view.config().WorkerCount===12 && view.config().ExportWorkerMode==="manual" && view.config().ExportWorkerCount===4,"save 12 title workers with 4 export workers");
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
    const streamWave=view.waveActions(["Kontrollerer stream · X"]);
    const metadataWave=view.waveActions(["Henter metadata · X"]);
    const parallelWave=view.waveActions(["Kontrollerer stream · X","Kontrollerer stream · Y","Venter på titler"]);
    check(streamWave.speed!==metadataWave.speed && streamWave.energy!==metadataWave.energy &&
        parallelWave.count===2 && parallelWave.speed>streamWave.speed && parallelWave.energy>streamWave.energy,
        "wave motion distinguishes actual task types and parallelism, excludes waiting");
    const readPath=$("tsjReadWave").firstElementChild, writePath=$("tsjExportWave").firstElementChild;
    const reduce=matchMedia("(prefers-reduced-motion: reduce)").matches;
    const idlePath=readPath.getAttribute("d");
    await nextFrame();
    if (reduce) {
        check(readPath.getAttribute("d")===idlePath && getComputedStyle($("tsjMotionPreference")).display!=="none","reduced-motion stops path updates and shows the option");
        $("tsjMotionToggle").click();
        await nextFrame();
        check(readPath.getAttribute("d")!==idlePath && $("tsjMotionToggle").getAttribute("aria-pressed")==="true","explicit page opt-in animates SVG");
        $("tsjMotionToggle").click();
        const reducedPath=readPath.getAttribute("d");
        await nextFrame();
        check(readPath.getAttribute("d")===reducedPath,"toggle restores reduced motion");
    } else {
        const first=readPath.getAttribute("d"), writeFirst=writePath.getAttribute("d");
        view.renderProgress(snapshot);
        await nextFrame();
        check(first!==readPath.getAttribute("d") && writeFirst!==writePath.getAttribute("d"),
            "both actual SVG paths change between frames and continue across an identical poll");
        check(readPath.getAttribute("d").startsWith("M0 ") && readPath.getAttribute("d").includes(" L600 "),
            "wave path rebuilt from sampled coordinates");
        view.renderProgress({...snapshot,workers:[],writerActivity:"",workerLimit:3,libraryScanPercent:null});
        const stopped=readPath.getAttribute("d");
        await nextFrame();
        check(stopped===readPath.getAttribute("d"),"idle path stops changing");
        view.renderProgress(snapshot);
    }
    const bounds=()=>["tsjProgressState","tsjProgressSource","tsjProgressPhase","tsjProgressTitle",
        "tsjProgressBarWrap","tsjProgressFound","tsjWorkerList","tsjProgressBatch","tsjProgressMessage"]
        .map(id=>{const r=$(id).getBoundingClientRect();return [r.y,r.height]})
        .concat([...$("tsjWorkerList").children].map(e=>{const r=e.getBoundingClientRect();return [r.y,r.height]}));
    const short={...snapshot,currentItemTitle:"Kort titel",message:"Klar"};
    view.renderProgress(short);
    const before=bounds(), long="Lang titel og en lang beskrivelse ".repeat(12);
    view.renderProgress({...short,phase:long,currentItemTitle:long,message:long,
        workers:["Meta "+long+" · "+long,"",short.workers[2]],workerLastActivities:["",long,""],writerActivity:"Skriver · "+long});
    check(JSON.stringify(bounds())===JSON.stringify(before),"banner, metrics and worker cards keep fixed geometry across long/short text: "+JSON.stringify([before,bounds()]));
    check($("tsjProgressTitle").title===long && $("tsjWorkerList").firstElementChild.querySelector(".tsjWorkerTitle").title===long,
        "clamped titles preserve the full text");
    view.renderProgress(snapshot);
    check($("tsjWorkerSummary").textContent.includes("2/3"),"active workers truthful");
    check($("tsjWriterStatus").textContent.includes("Skriver beskrivelse") && $("tsjWriterStatus").parentElement===$("tsjWorkerList"),"writer operation inside visible grid");
    check($("tsjWorkerList").children.length===4 && $("tsjWorkerList").children[1].textContent.includes("Sidste titel"),
        "all title cards visible including idle worker's last operation");
    check($("tsjWorkerList").children[2].querySelector(".tsjWorkerOperation").textContent==="Stream" &&
        $("tsjWorkerList").children[2].querySelector(".tsjWorkerTitle").textContent==="T","operation and title in same card");
    check($("tsjWriterHistoryList").textContent.includes("Billede hentet"),"writer history");
    check(!$("tsjWorkerList").querySelector("img"),"worker strings display without HTML");
    const distributed={...snapshot, workerLimit:12, exportWorkerLimit:4,
        exportWorkers:["Skriver beskrivelse","Skriver billeder","Venter på titler",""],
        exportWorkerTitles:["Film A","<b>Film B</b>","",""],
        exportWorkerLastActivities:["","","Gemte undertekst · Film C",""],
        queuedFiles:5, exportedItems:37};
    view.renderProgress(distributed);
    check($("tsjWorkerList").children.length===16,"12 title cards and 4 export cards");
    check($("tsjWorkerList").querySelectorAll(".writerJob.activeJob").length===2,"only two active export slots");
    check($("tsjWorkerList").querySelectorAll(".writerJob")[1].querySelector(".tsjWorkerTitle").textContent==="<b>Film B</b>","export title is separate and escaped");
    check($("tsjWorkerList").querySelectorAll(".writerJob")[2].textContent.includes("Film C"),"idle export worker shows prior operation");
    const counts=$("tsjWorkerSummary").textContent;
    check(counts.includes("2/12") && counts.includes("2/4") && counts.includes("eksporten 5") && counts.includes("Eksporteret 37"),"format includes measured active, pending including active, and completed totals");
    view.renderProgress({...distributed,workers:[],exportWorkers:["Venter på titler","","",""]});
    check(!("work" in $("tsjProgressPanel").dataset),"a queue total by itself must not animate");
    view.renderProgress(snapshot);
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
    view.renderProgress({...distributed,pauseRequested:true,canPause:false,canResume:true});
    check($("tsjProgressState").textContent==="Pause anmodet" && !$("tsjResumeBtn").disabled,"server acknowledges pending pause only");
    view.renderProgress({...distributed,isPaused:true,pauseRequested:true,canPause:false,canResume:true});
    check($("tsjProgressState").textContent==="På pause"&&!$("tsjResumeBtn").disabled&&!("work" in $("tsjProgressPanel").dataset),"real pause shown and motion stopped");
    check(!$("tsjWorkerList").querySelector(".writerJob.activeJob"),"paused export slots are not active");
    $("tsjResumeBtn").click();
    check(calls[1].join(" ")==="POST TinyOnlineSource/Control/resume","resume posts correct endpoint");
    finishControl({success:true});await settle();
    check($("tsjProgressState").textContent==="På pause"&&$("tsjResumeBtn").disabled,"resume waits for actual server status");
    view.renderProgress(distributed);
    check($("tsjProgressState").textContent==="Kører" && !$("tsjStopBtn").disabled,"resume verified, stop unlocked");
    $("tsjStopBtn").click();
    check(calls[2].join(" ")==="POST TinyOnlineSource/Control/stop","stop posts correct endpoint");
    finishControl({Success:true});await settle();
    check($("tsjProgressState").textContent==="Kører","stop POST ack does not claim stopped");
    view.renderProgress({...distributed, stopRequested:true,canStop:false,canPause:false});
    check($("tsjProgressState").textContent==="Stop anmodet","request vs completed stop");
    view.renderProgress({...distributed,isRunning:false,isStopped:true,hasCompleted:true,canStop:false,canPause:false});
    check($("tsjProgressState").textContent==="Stoppet"&&$("tsjSyncControls").hidden&&!("work" in $("tsjProgressPanel").dataset),"server confirms stopped");
    view.renderProgress(distributed);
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
