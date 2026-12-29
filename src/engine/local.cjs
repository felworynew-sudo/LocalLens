const { Worker }=require('node:worker_threads');
const { join, resolve: resolvePath }=require('node:path');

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
function resolveModelFiles(config){
  if(!config || typeof config!=='object' || Array.isArray(config))
    throw new TypeError('bad model file configuration');
  const resolveFile=name=>{
    if(typeof name!=='string' || !name)
      throw new TypeError('bad model file configuration');
    return resolvePath(modelDir,name);
  };
  const vocabNames=config.vocabs || ['vocab.bin'];
  if(!Array.isArray(vocabNames)||vocabNames.length<1||vocabNames.length>2) throw new TypeError('bad model file configuration');
  const resolved={
    model:resolveFile(config.model),
    shortlist:resolveFile(config.shortlist),
    vocabs:vocabNames.map(resolveFile),
  };
  if(config.qualityModel) resolved.qualityModel=resolveFile(config.qualityModel);
  return resolved;
}
let localModelFiles;
try{ localModelFiles=resolveModelFiles(files); }
catch(err){ console.error(err.message); process.exit(2); }

// The worker reads model files directly into WASM memory. Only fixed paths from
// this trusted Node launcher are passed, never paths in RPC messages.
const worker=new Worker(join(__dirname,'worker','translator-worker.js'),{
  workerData:{localModelFiles},
});
let id=0;
const pending=new Map();
let fatalError=null;
let terminating=false;
function failPending(error){
  if(!pending.size) return;
  const requests=Array.from(pending.values());
  pending.clear();
  for(const {reject} of requests) reject(error);
}
worker.on('message',m=>{
  if(!m || typeof m.id!=='number') return;
  const request=pending.get(m.id);
  if(!request) return;
  pending.delete(m.id);
  if(m.error){
    const error=new Error(m.error.message || 'Translation worker error');
    if(m.error.name) error.name=m.error.name;
    if(m.error.stack) error.stack=m.error.stack;
    request.reject(error);
  }else request.resolve(m.result);
});
worker.on('error',err=>{
  if(!fatalError) fatalError=err;
  failPending(fatalError);
  if(!terminating) fail(fatalError);
});
worker.on('exit',code=>{
  if(!fatalError){
    fatalError=code===0
      ? new Error('Translation worker exited before completing the request')
      : new Error(`Translation worker exited with code ${code}`);
  }
  if(!terminating){
    failPending(fatalError);
    fail(fatalError);
  }
});
function call(name,...args){
  if(fatalError) return Promise.reject(fatalError);
  return new Promise((ok,fail)=>{
    const requestId=++id;
    pending.set(requestId,{resolve:ok,reject:fail});
    try{
      worker.postMessage({id:requestId,name,args});
    }catch(err){
      pending.delete(requestId);
      fail(err);
    }
  });
}
function fail(err){
  console.error(err && err.message ? err.message : String(err));
  process.exit(1);
}
(async()=>{
  const lines=require('node:readline').createInterface({input:process.stdin,crlfDelay:Infinity});
  const init=(async()=>{
    await call('initialize',{cacheSize:argv.includes('--careful')?256:1024,useNativeIntGemm:false});
    await call('loadTranslationModel',route,{
      // File paths are supplied once through workerData above; the model itself
      // is read by the worker without a parent-side allocation or transfer.
      config:{'gemm-precision':'int8shiftAlphaAll',...(argv.includes('--careful')
        ? {'beam-size':3,'skip-cost':false} : {'skip-cost':'true'})},
    });
  })();
  init.catch(fail);
  for await(const line of lines){
    await init;
    const texts=JSON.parse(line).map(text=>({text,html:false,qualityScores:false}));
    const out=await call('translate',{models:[route],texts});
    process.stdout.write(JSON.stringify(out.map(r=>r.target.text))+'\n');
  }
  if(fatalError) throw fatalError;
  terminating=true;
  await worker.terminate();
})().catch(fail);
