const { chromium }=require(process.env.TLJ_PLAYWRIGHT || 'playwright-core');
const { pathToFileURL } = require('node:url');
if (!process.argv[2]) throw Error('Provide generated fixture HTML path');
const args = process.env.TLJ_CHROMIUM_ARGS ? JSON.parse(process.env.TLJ_CHROMIUM_ARGS) : [];
const fixture = pathToFileURL(process.argv[2]).href;
(async()=>{
    for(const [width,height,reducedMotion] of [[1096,847,'no-preference'],[1280,920,'no-preference'],[390,844,'no-preference'],[1024,768,'reduce']]){
        const browser=await chromium.launch({executablePath:process.env.TLJ_CHROMIUM || undefined, args, headless:true});
        const page=await browser.newPage({viewport:{width,height},reducedMotion,locale:'da-DK',timezoneId:'Europe/Copenhagen'});
        page.on('pageerror', e=>console.log('pageerror:',e.message));
        await page.goto(fixture);
        await page.waitForFunction(()=>document.body.dataset.fixture);
        const outcome=await page.locator('body').getAttribute('data-fixture');
        console.log(width,height,reducedMotion,outcome);
        if(outcome!=='PASS') process.exitCode=1;
        await browser.close();
    }
})().catch(err=>{console.error(err);process.exit(1)});
