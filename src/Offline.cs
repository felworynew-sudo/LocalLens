using System.Diagnostics;
using System.Text;
using System.Text.Json;
namespace LocalLens;

internal sealed class RouteWorker
{
    public string From = "", To = "";
    public Process? Process;
    public bool Responded;
}

internal sealed class Offline : IDisposable
{
    const int ModelCacheLimit=512;
    const int WarmupModelCacheSize=8;
    static readonly TimeSpan ModelTimeout=TimeSpan.FromSeconds(40);
    // On a paging machine killing a worker halfway through its initial
    // model load only makes the next request start the same work again.
    static readonly TimeSpan StartupTimeout=TimeSpan.FromSeconds(90);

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
    readonly object saveLock=new();
    int dirty;
    System.Threading.Timer? saveTimer;

    readonly bool careful;
    public Offline(bool persistCache=true,bool careful=false){
        this.careful=careful;
        if(careful)persistCache=false;
        this.persistCache=persistCache&&Environment.GetEnvironmentVariable("LOCAL_LENS_NO_CACHE")!="1";
        string root=AppContext.BaseDirectory;
        lexicon=new Lexicon(new[]{
            Path.Combine(root,"phrases.tsv"),
            Path.Combine(root,"game.tsv"),
            Path.Combine(root,"ui.tsv"),
            Path.Combine(root,"game-ui.tsv"),
            PersonalGlossary
        });
        cacheTag=BuildCacheTag(Path.Combine(root,"engine"));
        if(this.persistCache)LoadModelCache();
    }

    public string CurrentSource{get{lock(pairLock)return sourceCode;}}
    public string CurrentTarget{get{lock(pairLock)return targetCode;}}

    public void Configure(string from,string to){
        if(string.IsNullOrWhiteSpace(from)||string.IsNullOrWhiteSpace(to))return;
        lock(pairLock){sourceCode=from;targetCode=to;}
        // Never start a process on the UI thread. SendRoute starts any
        // missing worker when the first uncached line arrives.
    }

    static bool SamePair((string From,string To) a,string from,string to)
        => string.Equals(a.From,from,StringComparison.OrdinalIgnoreCase)&&string.Equals(a.To,to,StringComparison.OrdinalIgnoreCase);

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
            if(lexicon.Translate(text) is string authoritative)return authoritative;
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
        var info=new ProcessStartInfo(Path.Combine(directory,"node.exe")){
            WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,
            StandardOutputEncoding=utf8,StandardInputEncoding=utf8
        };
        info.ArgumentList.Add("local.cjs");
        if(careful)info.ArgumentList.Add("--careful");
        info.ArgumentList.Add("--from");info.ArgumentList.Add(from);
        info.ArgumentList.Add("--to");info.ArgumentList.Add(to);
        info.ArgumentList.Add("--dir");info.ArgumentList.Add(files.Directory);
        info.ArgumentList.Add("--files");info.ArgumentList.Add(files.FilesJson);
        info.Environment.Remove("NODE_OPTIONS");
        var proc=Process.Start(info)??throw new InvalidOperationException("Bergamot");
        if(careful){try{proc.PriorityClass=ProcessPriorityClass.BelowNormal;}catch{}}
        if(existing==null){existing=new RouteWorker{From=from,To=to};workers[key]=existing;}
        existing.Process=proc;
        existing.Responded=false;
        return proc;
    }

    public void Start(){
        var (from,to)=Pair();
        var chain=RouteChain(from,to);
        lock(workerLock){
            if(Volatile.Read(ref disposed)!=0)return;
            foreach(var (f,t) in chain){
                try{StartRouteLocked(f,t);}catch{/* pack missing: started lazily after download */}
            }
        }
    }

    // Optional background warm-up: node initializes the model as soon as its
    // worker starts; one tiny inference also pays any wasm first-use cost.
    public void Warmup(){
        try{
            var (from,to)=Pair();
            if(!CanTranslatePair(from,to))return;
            string probe=from switch{
                "en"=>"Localization startup probe",
                "ru"=>"Пробный запуск системы",
                "de"=>"Lokalisierung Starttest",
                "fr"=>"Test de démarrage local",
                "es"=>"Prueba de inicio local",
                _=>"Hello"
            };
            Fill(new[]{probe},false).GetAwaiter().GetResult();
        }catch{}
    }

    async Task<string?[]> SendRoute(string from,string to,List<string> phrases){
        Process current;
        RouteWorker route;
        TimeSpan readTimeout;
        lock(workerLock){
            if(Volatile.Read(ref disposed)!=0)return Array.Empty<string?>();
            current=StartRouteLocked(from,to);
            route=workers[from+">"+to];
            readTimeout=route.Responded?ModelTimeout:StartupTimeout;
        }
        try{
            string payload=JsonSerializer.Serialize(phrases);
            await current.StandardInput.WriteLineAsync(payload).WaitAsync(ModelTimeout).ConfigureAwait(false);
            string? line=await current.StandardOutput.ReadLineAsync().WaitAsync(readTimeout).ConfigureAwait(false)
                 ??throw new IOException("Bergamot");
            string?[]? translations;
            try{translations=JsonSerializer.Deserialize<string?[]>(line);}
            catch{translations=null;}
            if(translations is null)throw new IOException("Bergamot: пустой ответ");
            lock(workerLock){
                if(ReferenceEquals(current,route.Process))route.Responded=true;
            }
            return translations;
        }catch{
            StopRoute(from,to,current);
            throw;
        }
    }

    public async Task Fill(string[] phrases,bool persist=true){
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
            bool stored=false;
            for(int i=0;i<pending.Count&&i<results.Length;i++){
                string? result=results[i]?.Trim();
                if(string.IsNullOrEmpty(result))continue;
                if(result.Equals(pending[i],StringComparison.OrdinalIgnoreCase)||
                   result.Equals(canonical[i],StringComparison.OrdinalIgnoreCase))continue;
                if(!SourceLanguage.TargetLooksValid(to,result))continue;
                if(persist){StoreModel(pairKey,canonical[i],result);stored=true;}
            }
            if(stored&&persist)ScheduleSave();
        }finally{fillGate.Release();}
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

    void StopRoute(string from,string to,Process? expected=null){
        Process? target=null;
        lock(workerLock){
            string key=from+">"+to;
            if(workers.TryGetValue(key,out RouteWorker? w)){
                if(expected is not null&&!ReferenceEquals(w.Process,expected))return;
                target=w.Process;w.Process=null;
            }else if(expected is not null){target=expected;}
        }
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
