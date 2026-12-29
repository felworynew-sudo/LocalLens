using Windows.AI.MachineLearning;
using System.Text;
namespace LocalLens;

internal sealed class TinyReader:IDisposable {
    readonly LearningModel model;
    readonly LearningModelSession session;
    readonly string[] symbols;
    readonly LearningModelBinding binding;
    readonly string inputName,outputName;
    readonly long[] shape={1,3,48,0};
    bool nativeInput=true;
    // Native WinML session options from windows.ai.machinelearning.native.h.
    // Avoid the default per-core pool for a handful of secondary line crops.
    static unsafe bool CpuOption(LearningModelSessionOptions options,Guid id,uint value){
        nint ptr=((WinRT.IWinRTObject)options).NativeObject.ThisPtr;
        if(System.Runtime.InteropServices.Marshal.QueryInterface(ptr,in id,out var native)<0)return false;
        try{
            var vt=*(nint**)native;
            return ((delegate* unmanaged[Stdcall]<nint,uint,int>)vt[3])(native,value)>=0;
        }finally{System.Runtime.InteropServices.Marshal.Release(native);GC.KeepAlive(options);}
    }
    public TinyReader(Func<bool>? cancel=null){
        string folder=Path.Combine(AppContext.BaseDirectory,"tiny");
        symbols=["",..File.ReadAllLines(Path.Combine(folder,"characters.txt"))," "];
        model=LearningModel.LoadFromFilePath(Path.Combine(folder,"english.onnx"));
        try{
            if(cancel?.Invoke()==true)throw new OperationCanceledException();
            inputName=model.InputFeatures[0].Name;
            outputName=model.OutputFeatures[0].Name;
            // Single-use graph: transfer weights to the session instead of
            // retaining a separate copy of the loaded model while reading.
            var options=new LearningModelSessionOptions{CloseModelOnSessionCreation=true};
            if(!CpuOption(options,new Guid("c71e953f-37b4-4564-8658-d8396866db0d"),1))
                throw new NotSupportedException("Single-threaded WinML required");
            CpuOption(options,new Guid("5da37a26-0526-414b-91e4-2a0fa3ddba40"),0);
            session=new LearningModelSession(model,new LearningModelDevice(LearningModelDeviceKind.Cpu),options);
            try{binding=new LearningModelBinding(session);}
            catch{session.Dispose();throw;}
        }catch{model.Dispose();throw;}
    }
    public void Dispose(){try{session.Dispose();}finally{model.Dispose();}}

    // Bilinear sampling from a tiny line of text. One luminance channel
    // repeated in BGR avoids subpixel colour fringes and padded bitmaps.
    internal unsafe (string Text,float Confidence) Read(Frame f,Rectangle ink,int mode=0,int rgb=-1,Func<bool>? cancel=null){
        int pad=Math.Max(1,(int)Math.Round(ink.Height*(mode==1?.36:.18)));
        int h=ink.Height+pad*2,w=ink.Width+Math.Max(4,pad*2);
        int inkWidth=Math.Clamp((int)Math.Ceiling(48d*w/h),24,640);
        int cols=Math.Max(160,(inkWidth+31)/32*32);
        shape[3]=cols;
        int length=48*cols*3;
        TensorFloat? input=null;
        try{
            if(nativeInput){
                // The native tensor owns the only input buffer. No large
                // managed arrays per width, no pinning of the captured frame.
                input=TensorFloat.Create(shape);
                var target=BufferOf(input,length);
                if(!target.IsEmpty)
                    Encode(f,ink,mode,rgb,pad,h,w,inkWidth,cols,target);
                else{
                    input.Dispose();input=null;nativeInput=false;
                }
            }
            if(input==null){
                // Compatibility path for providers that cannot map a CPU tensor.
                var pixels=GC.AllocateUninitializedArray<float>(length);
                Encode(f,ink,mode,rgb,pad,h,w,inkWidth,cols,pixels);
                input=TensorFloat.CreateFromArray(shape,pixels);
            }
            if(cancel?.Invoke()==true)throw new OperationCanceledException();
            try{
                binding.Bind(inputName,input);
                var result=session.Evaluate(binding,"");
                using var output=(TensorFloat)result.Outputs[outputName];
                if(cancel?.Invoke()==true)throw new OperationCanceledException();
                var dimensions=output.Shape;
                if(dimensions.Count!=3 || dimensions[0]!=1 || dimensions[1]<=0 || dimensions[2]!=symbols.Length)
                    throw new InvalidDataException("Unexpected tensor shape");
                int classes=symbols.Length;
                int count=checked((int)(dimensions[1]*classes));
                if(count<=0||count>2_000_000)throw new InvalidDataException("Unexpected tensor size");
                var scores=BufferOf(output,count);
                if(!scores.IsEmpty)return Decode(scores,classes);
                return Decode(output.GetAsVectorView().ToArray(),classes);
            }finally{
                // The WinRT binding otherwise keeps references to its tensors
                // until a later collection, even when managed wrappers die.
                binding.Clear();
            }
        }finally{input?.Dispose();}
    }

    // ITensorNative.GetBuffer. The span is valid only for the lifetime of the
    // CPU tensor. Callers hold its wrapper in a using/finally around every use.
    static unsafe Span<float> BufferOf(TensorFloat tensor,int count){
        nint ptr=((WinRT.IWinRTObject)tensor).NativeObject.ThisPtr;
        var id=new Guid("52f547ef-5b03-49b5-82d6-565f1ee0dd49");
        if(System.Runtime.InteropServices.Marshal.QueryInterface(ptr,in id,out var native)<0)return default;
        try{
            var vt=*(nint**)native;
            byte* data=null;uint capacity=0;
            if(((delegate* unmanaged[Stdcall]<nint,byte**,uint*,int>)vt[3])(native,&data,&capacity)>=0&&
               data!=null&&capacity>=count*sizeof(float))
                return new Span<float>(data,count);
            return default;
        }finally{System.Runtime.InteropServices.Marshal.Release(native);GC.KeepAlive(tensor);}
    }

    static void Encode(Frame f,Rectangle ink,int mode,int rgb,int pad,int h,int w,int inkWidth,int cols,Span<float> a){
        int plane=48*cols;
        int offset=ink.Left-Math.Max(2,pad);
        int top=ink.Top-pad;
        static int Y(int c)=>((c>>16&255)*77+(c>>8&255)*150+(c&255)*29)>>8;
        int l=255,u=0;
        for(int y=ink.Top;y<ink.Bottom;y++)
            for(int x=ink.Left;x<ink.Right;x++){int v=Y(f.At(x,y));l=Math.Min(l,v);u=Math.Max(u,v);}
        float fact=mode==1?1f/127.5f:2f/Math.Max(24,u-l);
        float Value(int x,int y){
            if(rgb>=0){
                if(!ink.Contains(x,y))return 1f;
                return Frame.Diff(f.At(x,y),rgb)<20?-1f:1f;
            }
            int v=Y(f.At(Math.Clamp(x,0,f.W-1),Math.Clamp(y,0,f.H-1)));
            return Math.Clamp((v-(mode==1?0:l))*fact-1,-1,1);
        }
        for(int j=0;j<48;j++){
            float v=top+(j+.5f)*h/48-.5f;int y=(int)Math.Floor(v);v-=y;
            for(int i=0;i<inkWidth;i++){
                float t=offset+(i+.5f)*w/inkWidth-.5f;int x=(int)Math.Floor(t);t-=x;
                float z=(1-v)*((1-t)*Value(x,y)+t*Value(x+1,y))+
                        v*((1-t)*Value(x,y+1)+t*Value(x+1,y+1));
                int k=j*cols+i;
                a[k]=z;
            }
        }
        // All three channels are identical. Copy from the first plane after
        // clearing its padding, avoiding stale pixels independently of WinML.
        var first=a[..plane];
        if(inkWidth<cols)for(int j=0;j<48;j++)
            first.Slice(j*cols+inkWidth,cols-inkWidth).Clear();
        first.CopyTo(a.Slice(plane,plane));
        first.CopyTo(a.Slice(plane*2,plane));
    }

    internal static void TestEncoding(Frame f,Action<bool,string> require){
        // No model or file loading. Catch stale tail values in a partially
        // filled tensor and differences between the three grayscale channels.
        const int cols=32,used=27,plane=cols*48;
        var a=new float[3*plane];
        Array.Fill(a,float.NaN);
        Encode(f,new Rectangle(7,5,12,6),0,-1,1,8,16,used,cols,a);
        bool valid=true;
        for(int i=0;i<plane;i++)
            valid&=float.IsFinite(a[i]) && a[i]==a[i+plane] && a[i]==a[i+2*plane] &&
                (i%cols<used || a[i]==0);
        require(valid,"tiny input planes match and padding is cleared");
    }

    (string Text,float Confidence) Decode(ReadOnlySpan<float> scores,int classes){
        int last=0,n=0;
        var text=new StringBuilder();float sum=0;
        for(int i=0;i<scores.Length;i+=classes){
            int id=0;
            for(int k=1;k<classes;k++)if(scores[i+k]>scores[i+id])id=k;
            if(id!=0&&id!=last){text.Append(symbols[id]);sum+=scores[i+id];n++;}
            last=id;
        }
        return (text.ToString().Trim(),sum/Math.Max(1,n));
    }
}
