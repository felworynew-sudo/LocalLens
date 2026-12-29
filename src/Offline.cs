using System.Diagnostics;
using System.Text;
using System.Text.Json;
namespace LocalLens;

internal sealed class RouteWorker
{
    public string From = "", To = "";
    public Process? Process;
    public bool Responded;
    public long LastUse;
}

internal sealed class Offline : IDisposable
{
    const int ModelCacheLimit=512;
    const int WarmupModelCacheSize=8;
    const long IdleReleaseMs=18000;
    static readonly TimeSpan ModelTimeout=TimeSpan.FromSeconds(40);
    // One deadline for the request, including delivery through the pipe.
    // Refinement is optional and must give up before it becomes a stale job.
    static readonly TimeSpan StartupTimeout=TimeSpan.FromSeconds(20);
    static readonly TimeSpan ReviewTimeout=TimeSpan.FromSeconds(12);

    internal static readonly string PersonalGlossary=Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LocalLens","custom.tsv");
    static readonly string CachePath=Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LocalLens","model-cache.tsv");
    readonly Lexicon lexicon;
    // Bounded, separately stored model output; consulted only after the dictionary.
    // Key = "from>to\u0001canonical source"; persisted locally across restarts.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> modelCache=new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<KeyValuePair<string,string>> modelOrder=new();
    readonly object modelLock=new();
    readonly object pairLock=new();
    readonly object workerLock=new();
    readonly SemaphoreSlim fillGate=new(1,1);
    readonly Dictionary<string,RouteWorker> workers=new(StringComparer.OrdinalIgnoreCase);
    readonly bool persistCache;
    readonly string cacheTag;
    string sourceCode="en",targetCode="ru";
    int disposed;
    int active;
    int ready;
    readonly object saveLock=new();
    int dirty;
    System.Threading.Timer? saveTimer;

    readonly bool careful;
    static readonly string refinementRoot=Path.Combine(AppContext.BaseDirectory,"refiner");
    static readonly string pythonRunner=Path.Combine(refinementRoot,"runtime","python.exe");
    static int opusUnavailable;
    internal static readonly bool HasOpus=Environment.GetEnvironmentVariable("LOCALLENS_OPUS")!="0"&&
        File.Exists(pythonRunner)&&File.Exists(Path.Combine(refinementRoot,"worker.py"))&&
        File.Exists(Path.Combine(refinementRoot,"opus-mt-en-ru-ctranslate2-int8","model.bin"));
    internal static bool UseOpus=>HasOpus&&Volatile.Read(ref opusUnavailable)==0;
    internal bool UsingOpus {get; private set;}
    int answerRevision;
    internal int AnswerRevision=>Volatile.Read(ref answerRevision);
    public Offline(bool persistCache=true,bool careful=false,Offline? shareDictionary=null){
        this.careful=careful;
        if(careful)persistCache=false;
        this.persistCache=persistCache&&Environment.GetEnvironmentVariable("LOCAL_LENS_NO_CACHE")!="1";
        string root=AppContext.BaseDirectory;
        // Immutable after construction. A second model needs no duplicate
        // copy of the bundled phrases or the current personal glossary.
        lexicon=shareDictionary?.lexicon??new Lexicon(new[]{
            Path.Combine(root,"phrases.tsv"),
            Path.Combine(root,"game.tsv"),
            Path.Combine(root,"ui.tsv"),
            Path.Combine(root,"game-ui.tsv"),
            PersonalGlossary
        });
        cacheTag=this.persistCache?BuildCacheTag(Path.Combine(root,"engine")):string.Empty;
        if(this.persistCache)LoadModelCache();
    }

    public string CurrentSource{get{lock(pairLock)return sourceCode;}}
    public string CurrentTarget{get{lock(pairLock)return targetCode;}}

    public void Configure(string from,string to){
        if(string.IsNullOrWhiteSpace(from)||string.IsNullOrWhiteSpace(to))return;
        lock(pairLock){sourceCode=from;targetCode=to;Interlocked.Increment(ref answerRevision);}
        // Never start a process on the UI thread. SendRoute starts any
        // missing worker when the first uncached line arrives.
    }

    internal static bool SamePair((string From,string To) a,string from,string to)
        => string.Equals(a.From,from,StringComparison.OrdinalIgnoreCase)&&string.Equals(a.To,to,StringComparison.OrdinalIgnoreCase);

    internal static bool IdleEligible(long idleMs,bool busy)=>!busy&&idleMs>=IdleReleaseMs;
    internal bool Cold=>Volatile.Read(ref ready)==0;

    (string From,string To) Pair(){lock(pairLock)return(sourceCode,targetCode);}

    public static bool CanTranslatePair(string from,string to){
        if(string.IsNullOrWhiteSpace(from)||string.IsNullOrWhiteSpace(to))return false;
        if(string.Equals(from,"auto",StringComparison.OrdinalIgnoreCase)||
           string.Equals(to,"auto",StringComparison.OrdinalIgnoreCase))return false;
        if(string.Equals(from,to,StringComparison.OrdinalIgnoreCase))return false;
        if(from=="en"&&to=="ru")return true;
        var reqs=LanguagePacks.Plan(from,to).Where(r=>r.Kind==PackKind.Model).ToList();
        return reqs.Count>0&&reqs.All(r=>r.Installed);
    }

    // Changing the bundled model or downloaded packs invalidates persisted
    // output; dictionary entries stay authoritative regardless.
    static string BuildCacheTag(string engineDirectory){
        var sb=new StringBuilder("v2");
        foreach(string name in new[]{"model.bin","lexicalShortlist.bin","vocab.bin"}){
            try{
                var info=new FileInfo(Path.Combine(engineDirectory,name));
                sb.Append('|').Append(name).Append(':')
                  .Append(info.Exists?info.Length:0).Append(':')
                  .Append(info.Exists?info.LastWriteTimeUtc.Ticks:0);
            }catch{ sb.Append('|').Append(name).Append(":0:0"); }
        }
        return sb.ToString();
    }

    static string PairKey(string from,string to)=>from.ToLowerInvariant()+">"+to.ToLowerInvariant();
    static string CacheKey(string pairKey,string canonical)=>pairKey+"\u0001"+canonical;

    void LoadModelCache(){
        try{
            if(!File.Exists(CachePath))return;
            var lines=File.ReadAllLines(CachePath,Encoding.UTF8);
            if(lines.Length==0||lines[0]!=("#LocalLensCache\t"+cacheTag))return;
            foreach(string line in lines.Skip(1)){
                string[] parts=line.Split('\t');
                if(parts.Length<3)continue;
                string pair=parts[0].Trim(),key=parts[1],value=parts[2];
                if(pair.Length==0||key.Length==0||value.Length==0)continue;
                string full=CacheKey(pair,key);
                if(modelCache.ContainsKey(full))continue;
                modelCache[full]=value;
                modelOrder.Enqueue(new KeyValuePair<string,string>(full,value));
            }
            while(modelOrder.Count>ModelCacheLimit)modelCache.TryRemove(modelOrder.Dequeue().Key,out _);
        }catch(IOException){}catch(UnauthorizedAccessException){}catch(ArgumentException){}
    }

    void ScheduleSave(){
        if(!persistCache)return;
        lock(modelLock){
            if(Volatile.Read(ref disposed)!=0||Interlocked.Exchange(ref dirty,1)!=0)return;
            saveTimer??=new System.Threading.Timer(_=>FlushCache());
            saveTimer.Change(600,Timeout.Infinite);
        }
    }

    void FlushCache(){
        lock(saveLock){
            if(Interlocked.Exchange(ref dirty,0)!=0)SaveModelCache();
        }
    }

    void SaveModelCache(){
        if(!persistCache)return;
        KeyValuePair<string,string>[] snapshot;
        lock(modelLock){
            snapshot=modelOrder.ToArray();
            if(snapshot.Length>Math.Max(ModelCacheLimit,WarmupModelCacheSize))snapshot=snapshot[^ModelCacheLimit..];
        }
        try{
            string? dir=Path.GetDirectoryName(CachePath);
            if(!string.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
            string temp=CachePath+".tmp";
            using(var writer=new StreamWriter(temp,false,new UTF8Encoding(false))){
                writer.WriteLine("#LocalLensCache\t"+cacheTag);
                foreach(var item in snapshot){
                    if(item.Key.Length==0||item.Value.Length==0)continue;
                    int sep=item.Key.IndexOf('\u0001');
                    if(sep<=0||sep+1>=item.Key.Length)continue;
                    string pair=item.Key[..sep],key=item.Key[(sep+1)..];
                    if(pair.Contains('\t')||key.Contains('\t')||item.Value.Contains('\t')||
                       key.Contains('\n')||key.Contains('\r')||item.Value.Contains('\n')||item.Value.Contains('\r'))continue;
                    writer.Write(pair);writer.Write('\t');writer.Write(key);writer.Write('\t');writer.WriteLine(item.Value);
                }
            }
            File.Move(temp,CachePath,true);
        }catch(IOException){}catch(UnauthorizedAccessException){}catch(ArgumentException){}
    }

    static string Normalize(string text)=>Lexicon.Canonical(text);

    static bool Russian(string s)=>s.Any(c=>c is >='\u0400' and <='\u04FF');

    bool TryModelLookup(string pairKey,string canonicalKey)
        => modelCache.TryGetValue(CacheKey(pairKey,canonicalKey),out var cached);

    string? LookupModel(string pairKey,string canonicalKey)
        => modelCache.TryGetValue(CacheKey(pairKey,canonicalKey),out var cached)?cached:null;

    // Exact dictionary lookup and wrapper peeling run first for the bundled
    // English -> Russian tables; other pairs use the per-pair model cache and
    // all pairs share the same wrapper/shortcut protection.
    public string? Translate(string text){
        if(string.IsNullOrWhiteSpace(text))return null;
        var (from,to)=Pair();
        if(string.Equals(from,to,StringComparison.OrdinalIgnoreCase))return null;
        if(from=="en"&&to=="ru"){
            if(Russian(text))return null;
            // A numbered noun (Train 8) must not use the isolated verb sense
            // from stripping the number. Preserve an explicit personal phrase.
            if(TinyAssist.Numbered(text) is string number)return lexicon.Exact(text)??number;
            if(lexicon.Translate(text) is string authoritative)return authoritative;
            if(ScreenTerms.Combat(text) is string term)return term;
        }
        string pairKey=PairKey(from,to);
        return lexicon.TranslateUsing(text,key=>LookupModel(pairKey,key));
    }

    // True only for exact en->ru dictionary/glossary answers, not the model cache.
    public bool InDictionary(string text){
        var (from,to)=Pair();
        return from=="en"&&to=="ru"&&!string.IsNullOrWhiteSpace(text)&&!Russian(text)&&lexicon.Translate(text) is not null;
    }

    // Fully covered preview for compound labels only (bundled EN -> RU only).
    public string? Draft(string text){
        var (from,to)=Pair();
        if(from!="en"||to!="ru")return null;
        if(string.IsNullOrWhiteSpace(text)||Russian(text))return null;
        string raw=text.Trim();
        string normalized=Normalize(raw);
        if(normalized.Length==0)return null;
        if(raw.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length<2)return null;
        string pairKey=PairKey(from,to);
        string? draft=lexicon.Draft(raw,key=>LookupModel(pairKey,key));
        if(string.IsNullOrEmpty(draft))return null;
        if(draft.Equals(raw,StringComparison.OrdinalIgnoreCase)||draft.Equals(normalized,StringComparison.OrdinalIgnoreCase))return null;
        if(!Russian(draft))return null;
        return draft;
    }

    List<(string From,string To)> RouteChain(string from,string to){
        var list=new List<(string,string)>();
        if(string.Equals(from,to,StringComparison.OrdinalIgnoreCase))return list;
        if(LanguagePacks.HasModel(from,to)){list.Add((from,to));return list;}
        if(from!="en"&&to!="en"&&LanguagePacks.HasModel(from,"en")&&LanguagePacks.HasModel("en",to)){
            list.Add((from,"en"));list.Add(("en",to));
        }
        return list;
    }

    Process StartRouteLocked(string from,string to){
        string key=from+">"+to;
        if(workers.TryGetValue(key,out RouteWorker? existing)&&existing.Process is{HasExited:false})return existing.Process;
        var files=LanguagePacks.GetRouteFiles(from,to)??throw new InvalidOperationException("Языковой пакет не установлен: "+LanguagePacks.RouteLabel(from,to));
        var directory=Path.Combine(AppContext.BaseDirectory,"engine");
        var utf8=new UTF8Encoding(false);
        UsingOpus=careful&&from=="en"&&to=="ru"&&UseOpus;
        var info=new ProcessStartInfo(UsingOpus?pythonRunner:Path.Combine(directory,"node.exe")){
            WorkingDirectory=UsingOpus?refinementRoot:directory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,
            StandardOutputEncoding=utf8,StandardInputEncoding=utf8
        };
        if(UsingOpus){
            foreach(var arg in new[]{"-I","-B","-u",Path.Combine(refinementRoot,"worker.py")})info.ArgumentList.Add(arg);
            info.Environment.Remove("PYTHONPATH");
            info.Environment.Remove("PYTHONHOME");
        }else{
        info.ArgumentList.Add("local.cjs");
        if(careful)info.ArgumentList.Add("--careful");
        info.ArgumentList.Add("--from");info.ArgumentList.Add(from);
        info.ArgumentList.Add("--to");info.ArgumentList.Add(to);
        info.ArgumentList.Add("--dir");info.ArgumentList.Add(files.Directory);
        info.ArgumentList.Add("--files");info.ArgumentList.Add(files.FilesJson);
        info.Environment.Remove("NODE_OPTIONS");
        }
        Process proc;
        try{proc=Process.Start(info)??throw new InvalidOperationException("Translation model");}
        catch when(UsingOpus){
            Interlocked.Exchange(ref opusUnavailable,1);
            if(Volatile.Read(ref disposed)!=0||!MemoryPressure.AllowCareful)throw;
            return StartRouteLocked(from,to);
        }
        if(careful){try{proc.PriorityClass=ProcessPriorityClass.BelowNormal;}catch{}}
        if(existing==null){existing=new RouteWorker{From=from,To=to};workers[key]=existing;}
        existing.Process=proc;
        existing.Responded=false;
        existing.LastUse=Environment.TickCount64;
        Interlocked.Exchange(ref ready,0);
        return proc;
    }

    public void Start()=>StartCore(null);

    // Process-only demand start: reuses the route worker and never queues a
    // synthetic translation or waits for model output.
    internal bool StartFor(string from,string to)=>StartCore((from,to));

    bool StartCore((string From,string To)? expected){
        Interlocked.Increment(ref active);
        try{
            if(Volatile.Read(ref disposed)!=0)return false;
            var pair=Pair();
            if(expected is {} want&&!SamePair(want,pair.From,pair.To))return false;
            var chain=RouteChain(pair.From,pair.To);
            if(chain.Count!=1)return false;
            lock(workerLock){
                if(Volatile.Read(ref disposed)!=0)return false;
                var current=Pair();
                if(!SamePair(pair,current.From,current.To))return false;
                bool started=false;
                foreach(var (f,t) in chain){
                    try{StartRouteLocked(f,t);started=true;}
                    catch{/* pack missing: started lazily after download */}
                }
                return started;
            }
        }finally{Interlocked.Decrement(ref active);}
    }


    static async Task<string?> Exchange(Process current,string payload){
        await current.StandardInput.WriteLineAsync(payload).ConfigureAwait(false);
        return await current.StandardOutput.ReadLineAsync().ConfigureAwait(false);
    }

    async Task<string?[]> SendRoute(string from,string to,List<string> phrases){
        Interlocked.Increment(ref active);
        try{
            Process current;
            RouteWorker route;
            TimeSpan readTimeout;
            long requestAt=Stopwatch.GetTimestamp();
            bool cold;
            lock(workerLock){
                if(Volatile.Read(ref disposed)!=0)return Array.Empty<string?>();
                current=StartRouteLocked(from,to);
                route=workers[from+">"+to];
                cold=!route.Responded;
                readTimeout=cold?StartupTimeout:careful?ReviewTimeout:ModelTimeout;
                route.LastUse=Environment.TickCount64;
            }
            try{
                string payload=JsonSerializer.Serialize(phrases);
                var remaining=readTimeout-Stopwatch.GetElapsedTime(requestAt);
                if(remaining<=TimeSpan.Zero)throw new TimeoutException();
                string? line=await Exchange(current,payload).WaitAsync(remaining).ConfigureAwait(false)
                     ??throw new IOException("Bergamot");
                string?[]? translations;
                try{translations=JsonSerializer.Deserialize<string?[]>(line);}
                catch{translations=null;}
                if(translations is null)throw new IOException("Bergamot: пустой ответ");
                lock(workerLock){
                    if(ReferenceEquals(current,route.Process)){
                        route.Responded=true;
                        route.LastUse=Environment.TickCount64;
                        Interlocked.Exchange(ref ready,1);
                    }
                }
                if(cold&&Diag.Enabled)Diag.Event("model_start",("careful",careful),("opus",UsingOpus),
                    ("ms",Stopwatch.GetElapsedTime(requestAt).TotalMilliseconds));
                return translations;
            }catch(Exception error){
                StopRoute(from,to,current);
                if(error is TimeoutException){
                    Diag.Event("model_timeout",("careful",careful),("cold",cold),("opus",UsingOpus));
                    // A timed-out refinement must not immediately launch a
                    // second engine under the same memory pressure.
                    if(UsingOpus&&Volatile.Read(ref disposed)==0)Interlocked.Exchange(ref opusUnavailable,1);
                    throw;
                }
                if(UsingOpus&&Volatile.Read(ref disposed)==0){
                    Interlocked.Exchange(ref opusUnavailable,1);
                    Diag.Event("review_fallback",("model","bergamot"));
                    if(MemoryPressure.AllowCareful)return await SendRoute(from,to,phrases).ConfigureAwait(false);
                }
                throw;
            }
        }finally{Interlocked.Decrement(ref active);}
    }

    public async Task Fill(string[] phrases,bool persist=true){
        Interlocked.Increment(ref active);
        try{
            if(phrases is null||phrases.Length==0)return;
            if(Volatile.Read(ref disposed)!=0)return;
            var (from,to)=Pair();
            if(string.Equals(from,to,StringComparison.OrdinalIgnoreCase))return;
            string pairKey=PairKey(from,to);
            var pending=new List<string>();
            var canonical=new List<string>();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(string phrase in phrases){
                if(string.IsNullOrWhiteSpace(phrase))continue;
                string key=Normalize(phrase);
                if(key.Length==0||!seen.Add(key))continue;
                if(Translate(phrase) is not null)continue;
                pending.Add(phrase.Trim());canonical.Add(key);
            }
            if(pending.Count==0)return;
            await fillGate.WaitAsync().ConfigureAwait(false);
            try{
                if(Volatile.Read(ref disposed)!=0)return;
                // Another Fill may have cached these while this one waited for the gate.
                var keepText=new List<string>();var keepKey=new List<string>();
                for(int i=0;i<pending.Count;i++){
                    if(Translate(pending[i]) is not null)continue;
                    keepText.Add(pending[i]);keepKey.Add(canonical[i]);
                }
                pending=keepText;canonical=keepKey;
                if(pending.Count==0)return;
                var chain=RouteChain(from,to);
                if(chain.Count==0)return;
                string?[] results;
                if(chain.Count==1){
                    results=await SendRoute(chain[0].From,chain[0].To,pending).ConfigureAwait(false);
                }else{
                    string?[] mid=await SendRoute(chain[0].From,chain[0].To,pending).ConfigureAwait(false);
                    var intermediate=new List<string>(pending.Count);
                    for(int i=0;i<pending.Count;i++){
                        string? m=i<mid.Length?mid[i]?.Trim():null;
                        intermediate.Add(string.IsNullOrEmpty(m)?pending[i]:m);
                    }
                    results=await SendRoute(chain[1].From,chain[1].To,intermediate).ConfigureAwait(false);
                }
                Diag.Event("fill_out",("n",pending.Count),("got",results.Length),("pair",pairKey),
                    ("ok",results.Length>0&&SourceLanguage.TargetLooksValid(to,results[0])));
                if(Volatile.Read(ref disposed)!=0)return;
                TouchRoutes(chain);
                bool stored=false;
                for(int i=0;i<pending.Count&&i<results.Length;i++){
                    string? result=results[i]?.Trim();
                    if(string.IsNullOrEmpty(result))continue;
                    if(result.Equals(pending[i],StringComparison.OrdinalIgnoreCase)||
                       result.Equals(canonical[i],StringComparison.OrdinalIgnoreCase))continue;
                    if(!SourceLanguage.TargetLooksValid(to,result))continue;
                    if(persist){StoreModel(pairKey,canonical[i],result);stored=true;}
                }
                if(stored&&persist){
                    Interlocked.Increment(ref answerRevision);
                    ScheduleSave();
                }
            }finally{fillGate.Release();}
        }finally{Interlocked.Decrement(ref active);}
    }

    void StoreModel(string pairKey,string canonicalKey,string translation){
        if(canonicalKey.Length==0||string.IsNullOrEmpty(translation))return;
        string full=CacheKey(pairKey,canonicalKey);
        lock(modelLock){
            if(modelCache.TryGetValue(full,out var existing)&&existing==translation)return;
            modelCache[full]=translation;
            modelOrder.Enqueue(new KeyValuePair<string,string>(full,translation));
            while(modelOrder.Count>ModelCacheLimit){
                var old=modelOrder.Dequeue();
                if(modelCache.TryGetValue(old.Key,out var current)&&current==old.Value)
                    modelCache.TryRemove(old.Key,out _);
            }
        }
    }

    void TouchRoutes(List<(string From,string To)> chain){
        if(chain.Count==0)return;
        long now=Environment.TickCount64;
        lock(workerLock){
            if(Volatile.Read(ref disposed)!=0)return;
            foreach(var (from,to) in chain){
                if(workers.TryGetValue(from+">"+to,out RouteWorker? w)&&w.Process is not null)
                    w.LastUse=now;
            }
        }
    }

    // Called periodically from the UI thread. It never waits for a lock,
    // never talks to a worker and never waits for an exiting process.
    internal void TrimIdle(){
        if(MemoryPressure.Low)TrimAt(Environment.TickCount64);
    }

    internal int TrimAt(long now){
        int count=0;
        bool busy=Volatile.Read(ref active)!=0;
        if(busy)return 0;
        if(!Monitor.TryEnter(workerLock))return 0;
        try{
            busy=Volatile.Read(ref active)!=0||Volatile.Read(ref disposed)!=0;
            if(busy)return 0;
            foreach(var w in workers.Values){
                Process? proc=w.Process;
                if(proc is null)continue;
                if(!IdleEligible(now-w.LastUse,busy))continue;
                // Keep ownership for a later retry if scheduling fails. New users
                // cannot acquire this route until workerLock is released.
                if(!TryReleaseInBackground(proc))continue;
                count++;
                w.Process=null;
                w.Responded=false;
                Interlocked.Exchange(ref ready,0);
            }
        }finally{Monitor.Exit(workerLock);}
        return count;
    }

    static bool TryReleaseInBackground(Process target){
        try{
            if(ThreadPool.QueueUserWorkItem(static state=>KillProcess(state),target,false))return true;
        }catch{}
        try{
            var thread=new Thread(static state=>KillProcess((Process)state!)){IsBackground=true};
            thread.Start(target);
            return true;
        }catch{return false;}
    }

    void StopRoute(string from,string to,Process? expected=null){
        Process? target=null;
        lock(workerLock){
            string key=from+">"+to;
            if(workers.TryGetValue(key,out RouteWorker? w)){
                if(expected is not null&&!ReferenceEquals(w.Process,expected))return;
                target=w.Process;w.Process=null;
            }else return;
        }
        if(target is not null)Interlocked.Exchange(ref ready,0);
        KillProcess(target);
    }

    static void KillProcess(Process? target){
        if(target is null)return;
        try{
            try{target.StandardInput.Close();}catch{}
            bool exited=false;
            try{exited=target.WaitForExit(250);}catch{}
            if(!exited){
                try{
                    if(!target.HasExited){
                        target.Kill(entireProcessTree:true);
                        target.WaitForExit(2000);
                    }
                }catch{}
            }
        }finally{try{target.Dispose();}catch{}}
    }

    public void Dispose(){
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        Interlocked.Exchange(ref ready,0);
        lock(modelLock)saveTimer?.Dispose();
        FlushCache();
        List<Process?> targets;
        lock(workerLock){
            targets=workers.Values.Select(w=>w.Process).ToList();
            foreach(var w in workers.Values)w.Process=null;
            workers.Clear();
        }
        foreach(var p in targets)KillProcess(p);
    }
}
