const { Worker }=require('node:worker_threads');
const { readFileSync }=require('node:fs');
const { join }=require('node:path');

// Route and pack are supplied by LocalLens. Defaults keep the bundled en->ru
// engine working when started without arguments.
const argv=process.argv.slice(2);
const opt={};
for(let i=0;i<argv.length;i++){
  const a=argv[i];
  if(a==='--from'||a==='--to'||a==='--dir'||a==='--files') opt[a.slice(2)]=argv[++i];
}
const route={
  from: opt.from || process.env.LOCAL_LENS_FROM || 'en',
  to: opt.to || process.env.LOCAL_LENS_TO || 'ru',
};
const modelDir=opt.dir || process.env.LOCAL_LENS_MODEL_DIR || __dirname;
let files={
  model:'model.bin',
  shortlist:'lexicalShortlist.bin',
  vocabs:['vocab.bin'],
};
if(opt.files){ try{ files=JSON.parse(opt.files); }catch{ console.error('bad --files JSON'); process.exit(2); } }
function data(name){
  const b=readFileSync(join(modelDir,name));
  return b.byteOffset===0&&b.byteLength===b.buffer.byteLength
    ? b.buffer : b.buffer.slice(b.byteOffset,b.byteOffset+b.length);
}
const worker=new Worker(join(__dirname,'worker','translator-worker.js'));
let id=0;
function call(name,...args){
  return new Promise((ok,fail)=>{
    worker.once('message',m=>m.error?fail(Error(m.error.message)):ok(m.result));
    // The main thread never reads the weights after loading. Transfer
    // ownership instead of cloning every model and vocabulary into the worker.
    if(name==='loadTranslationModel'){
      const {model,shortlist,vocabs}=args[1];
      worker.postMessage({id:++id,name,args},[model,shortlist,...vocabs]);
    }else worker.postMessage({id:++id,name,args});
  });
}
(async()=>{
  const lines=require('node:readline').createInterface({input:process.stdin,crlfDelay:Infinity});
  const init=(async()=>{
    await call('initialize',{cacheSize:16384,useNativeIntGemm:false});
    await call('loadTranslationModel',route,{
      model:data(files.model),
      shortlist:data(files.shortlist),
      vocabs:(files.vocabs||['vocab.bin']).map(data),
      // The foreground worker always keeps greedy decoding. A separate, idle-only
      // process can evaluate three alternatives per decoding step.
      config:{'gemm-precision':'int8shiftAlphaAll',...(argv.includes('--careful')
        ? {'beam-size':3,'skip-cost':false} : {'skip-cost':'true'})},
    });
  })();
  for await(const line of lines){
    await init;
    const texts=JSON.parse(line).map(text=>({text,html:false,qualityScores:false}));
    const out=await call('translate',{models:[route],texts});
    process.stdout.write(JSON.stringify(out.map(r=>r.target.text))+'\n');
  }
  await worker.terminate();
})().catch(err=>{console.error(err.message);process.exit(1)});
