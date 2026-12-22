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
let ended;
const $ = id => document.getElementById(id);
let fakeNow=10000;
Object.defineProperty(performance,"now",{value:()=>fakeNow});
const src={Id:"dr' onmouseenter='x", Name:"DR <b>Nord</b>", Url:"https://dr.dk/drtv", Provider:"drtv",
Enabled:true, ValidCount:4791, DrmCount:1137, MissingLinkCount:2, UnavailableCount:1139,
InvalidCount:1, InvalidDetails:["Faktisk 500"], SkipDetails:["Film (45): DRM"], CatalogWarning:"Forældet liste 404"};
let latestConfig={Sources:[src],WorkerCount:7,WorkerMode:"auto",CatalogIntervalHours:4,LastFullUtc:"2026-12-01T10:00:00Z",LastCatalogAttemptUtc:"2026-12-22T13:00:00Z"};
window.ApiClient={getPluginConfiguration:async()=>structuredClone(latestConfig),getUrl:x=>x,ajax:async()=>({})};
window.Dashboard={showLoadingMsg(){},hideLoadingMsg(){}};
const check=(condition, message)=>{if(!condition) throw Error(message)};
async function validate(){
    const view=window.uiFixture;
    view.bindEvents();
    await view.loadConfig(false);
    view.stopPolling();
    check($("tsjNextScan").textContent.includes("katalogforsøg") && $("tsjNextScan").textContent.includes("22.") && !$("tsjNextScan").textContent.includes("01.12"),"next scan bases on last attempt");
    check($("tsjWorkerMode").value==="auto" && $("tsjManualWorkers").hidden,"load auto profile");
    $("tsjWorkerMode").value="manual";$("tsjWorkerMode").dispatchEvent(new Event("change"));
    check(!$("tsjManualWorkers").hidden && $("tsjWorkers").value==="7","load exact old manual 7");
    $("tsjWorkers").value="8";view.collectFormIntoConfig();
    check(view.config().WorkerMode==="manual"&&view.config().WorkerCount===8,"save manual 8");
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
        processCpuPercent:11.2, processMemoryMb:123, recentSkipped:["DRM"], recentErrors:[]};
    view.renderProgress(snapshot);
    check($("tsjProgressPanel").dataset.work==="writer","animates with actual work");
    check(getComputedStyle(document.querySelector(".waves")).animationName===(matchMedia("(prefers-reduced-motion: reduce)").matches ? "none" : "tsjWorkWave"),"waves CSS honors reduced motion");
    check($("tsjWorkerSummary").textContent.includes("2/3"),"active workers truthful");
    check($("tsjWriterStatus").textContent.includes("Skriver beskrivelse"),"writer operation");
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
    check(!$("tsjWorkerPanel").hidden && $("tsjWriterStatus").hidden && $("tsjWriterHistoryList").children.length===1,"writer history after completion");
    view.renderProgress({...snapshot,currentSourceIndex:2,catalogProcessed:130,catalogValid:130});
    check($("tsjRateLine").getAttribute("points")==="","reset throughput when source changes");
    view.stopPolling();
    check(!("work" in $("tsjProgressPanel").dataset),"stop waves when polling ends");
    if (matchMedia("(max-width: 590px)").matches)
        check(document.documentElement.scrollWidth <= window.innerWidth, "no horizontal mobile overflow");
    document.body.dataset.fixture="PASS";
}
validate().catch(error=>{document.body.dataset.fixture="FAIL "+error.message});
</script>'''
Path(sys.argv[1]).write_text(src.replace('</body>', a + '</body>'), encoding='utf-8')
