using System.Drawing;

namespace LocalLens;

// Closed vocabulary for tiny UI labels. Returning null is intentional: unknown
// text can be filenames, user data or a texture. Never echo it as a repair.
internal static class TinyLexicon
{
    static readonly string[] Labels = {
        "Apply",
        "Cancel",
        "Close",
        "Settings",
        "Save",
        "Search",
        "Help",
        "Remove",
        "Reset",
        "General",
        "Advanced",
        "Options",
        "Rename",
        "Properties",
        "Display",
        "Appearance",
        "Accessibility",
        "Notifications",
        "Privacy",
        "Personalization",
        "System",
        "Devices",
        "Bluetooth and devices",
        "Network and Internet",
        "Privacy and security",
        "Time and language",
        "Windows Update",
        "Check for updates",
        "Advanced settings",
        "Advanced options",
        "Restore defaults",
        "Save changes",
        "Discard changes",
        "Learn more",
        "Open settings",
        "Display settings",
        "System settings",
        "Keyboard settings",
        "Mouse settings",
        "Sound settings",
        "Startup apps",
        "Default apps",
        "Installed apps",
        "Task Manager",
        "Control Panel",
        "File Explorer",
        "Command Prompt",
        "Run as administrator",
        "Always on top",
        "Environment variables",
        "System variables",
        "User variables",
        "Default variables",
        "Applied variables",
        "Add variable",
        "Edit variable",
        "New variable",
        "New profile",
        "Edit profile",
        "Delete profile",
        "PowerToys profile",
        "Profiles",
        "Image Resizer",
        "Small",
        "Medium",
        "Large",
        "Custom",
        "Resize",
        "Make pictures smaller but not larger",
        "Ignore the orientation of pictures",
        "Resize the original pictures (don't create copies)",
        "Remove metadata that doesn't affect rendering",
        "Keyboard Manager",
        "Enable Keyboard Manager",
        "Learn more about Keyboard Manager",
        "Keys",
        "Shortcuts",
        "Remap a key",
        "Remap a shortcut",
        "Keyboard shortcuts",
        "Shortcut guide",
        "Use regular expressions",
        "Match all occurrences",
        "Match whole word",
        "Match case",
        "Case sensitive",
        "Case insensitive",
        "Search for",
        "Replace with",
        "Replace all",
        "Find next",
        "Find previous",
        "Select all",
        "Select none",
        "Copy as path",
        "Open with",
        "Open file location",
        "New folder",
        "New window",
        "New tab",
        "Close window",
        "Close tab",
        "File name extensions",
        "Hidden items",
        "Filename + extension",
        "Filename only",
        "Extension only",
        "Include files",
        "Include folders",
        "Include subfolders",
        "Open Action Center",
        "Display and hide the desktop",
        "Open File Explorer",
        "Open Xbox Game Bar",
        "Open voice typing",
        "Open the Cast quick action",
        "Lock your PC or switch accounts",
        "Minimize all windows",
        "Open Run dialog box",
        "Open Search",
        "Open Accessibility settings",
        "Open Quick Link menu",
        "Open Clipboard history",
        "Temporarily peek at the desktop",
        "Open emoji panel",
        "Open task view",
        "Capture a screenshot",
        "Open Narrator",
        "Zoom using Magnifier",
        "Add a virtual desktop",
        "Switch between virtual desktops",
        "Snap left",
        "Snap right",
        "Maximize",
        "Minimize",
        "Show All Panels",
        "Hide All Panels",
        "Show Property Panel",
        "Hide Property Panel",
        "Show Animation Panel",
        "Hide Animation Panel",
        "Show Details",
        "Hide Details",
        "Zoom In",
        "Zoom Out",
        "Camera View",
        "Reset Camera",
        "Shading",
        "Units",
        "Show Grid",
        "Hide Grid",
        "Screen Mode",
        "Model Viewer",
        "Mixed Reality",
        "Standard Screen Mode",
        "Full Screen Mode",
        "Full Screen Mode with Panels",
        "Exclusive Full Screen Mode",
    };

    sealed record Label(string Text, string[] Words);
    static readonly Dictionary<string,string> Exact = Labels.ToDictionary(x=>x, StringComparer.OrdinalIgnoreCase);
    static readonly ILookup<int, Label> ByWords = Labels
        .Select(x=>new Label(x,x.ToLowerInvariant().Split(' '))).ToLookup(x=>x.Words.Length);
    static readonly HashSet<string> Vocabulary = new(Labels.SelectMany(x=>x.ToLowerInvariant().Split(' ')),
        StringComparer.Ordinal);

    internal static string? Repair(string text, float confidence, Rectangle ink)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 68 || !float.IsFinite(confidence) ||
            confidence < .66f || confidence > 1 || ink.Height < 3 || ink.Width < 8) return null;
        text = text.Trim(' ');
        if (text.Length < 4) return null;
        // Punctuation is allowed only as part of a verbatim known label.
        foreach (char c in text)
            if (!char.IsAsciiLetter(c) && c is not (' ' or '\'' or '(' or ')' or '+')) return null;
        if (text.Contains("  ", StringComparison.Ordinal))
            text = string.Join(" ",text.Split(' ',StringSplitOptions.RemoveEmptyEntries));
        float pitch = ink.Width / (ink.Height * (float)text.Length);
        if (pitch < .19f || pitch > 1.12f) return null;
        if (Exact.TryGetValue(text,out var exact))
        {
            for (int i=1;i<text.Length;i++)
                if (char.IsAsciiLetterLower(text[i-1]) && char.IsAsciiLetterUpper(text[i]) &&
                    !char.IsAsciiLetterUpper(exact[i])) return null;
            float floor = text.Contains(' ') ? .70f : text.Length <= 5 ? .90f : .83f;
            return confidence >= floor ? exact : null;
        }

        // Do not infer word boundaries. A merged line is not a command, even
        // if a substring happens to be one. Never approximate single labels.
        if (text.Length < 9 || !text.Contains(' ')) return null;
        for (int i=0;i<text.Length;i++)
        {
            char c = text[i];
            if (c == ' ') continue;
            if (!char.IsAsciiLetter(c) ||
                (i>0 && char.IsAsciiLetterLower(text[i-1]) && char.IsAsciiLetterUpper(c))) return null;
        }
        var words = text.ToLowerInvariant().Split(' ');
        int first = int.MaxValue, second = int.MaxValue;
        Label? best = null;
        foreach (var label in ByWords[words.Length])
        {
            int length = label.Text.Length;
            if (Math.Abs(length-text.Length)*4 > length || label.Text.Contains('\'')) continue;
            int edits=0;
            for (int i=0;i<words.Length && edits<second;i++)
                edits+=Distance(words[i],label.Words[i]);
            if (edits < first) { second=first; first=edits; best=label; }
            else if (edits<second) second=edits;
        }
        if (best is null || second-first<2) return null;
        int n = best.Text.Length;
        if (first > n*.36f || (n < 13 && first>2) || (confidence<.74f && n<16)) return null;
        int anchors=0, weaker=0;
        for (int i=0;i<words.Length;i++)
        {
            string from=words[i], to=best.Words[i];
            int d=Distance(from,to);
            if (d>0)
            {
                // Refuse to turn an already meaningful word into a different
                // action or polarity (e.g. Show/Hide, In/Out, All/None).
                if (Vocabulary.Contains(from) || to.Length<=2 ||
                    d>(to.Length*3+4)/5 || (d>1 && from[0]!=to[0] && from[^1]!=to[^1]))
                    return null;
                if (d*3>to.Length) weaker++;
            }
            if (to.Length>=3 && d*3<=to.Length) anchors++;
        }
        if (anchors==0 || (first*4>n && (weaker>1 || (confidence<.74f && anchors<2)))) return null;
        return best.Text;
    }

    // Do a final pass on the two existing decodes. Only an independently
    // recognised neighbour can supply context. A contextual guess must not
    // recursively unlock the next one.
    enum Family { Unknown, Keyboard, Environment, Files, Shortcuts, Viewer }
    static Family Group(string text) => text switch
    {
        "Keyboard Manager" or "Enable Keyboard Manager" or "Learn more about Keyboard Manager" or
        "Remap a key" or "Remap a shortcut" => Family.Keyboard,
        "PowerToys profile" or "Environment variables" or "System variables" or "Applied variables" or
        "User variables" or "Default variables" or "Add variable" or "Edit variable" or
        "New variable" or "New profile" or "Edit profile" or "Delete profile" => Family.Environment,
        "Use regular expressions" or "Match all occurrences" or "Case sensitive" or
        "Case insensitive" or "Filename + extension" or "Filename only" or "Extension only" or
        "Include files" or "Include folders" or "Include subfolders" or "Replace with" => Family.Files,
        "Shortcut guide" or "Open Action Center" or "Display and hide the desktop" or
        "Open File Explorer" or "Open Xbox Game Bar" or "Open voice typing" or "Open settings" or
        "Open the Cast quick action" or "Lock your PC or switch accounts" or "Minimize all windows" or
        "Open Run dialog box" or "Open Search" or "Open Accessibility settings" or
        "Open Quick Link menu" or "Open Clipboard history" or "Temporarily peek at the desktop" or
        "Open emoji panel" or "Open task view" or "Capture a screenshot" or "Open Narrator" or
        "Zoom using Magnifier" or "Add a virtual desktop" or "Switch between virtual desktops" => Family.Shortcuts,
        "Show All Panels" or "Hide All Panels" or "Show Property Panel" or "Hide Property Panel" or
        "Show Animation Panel" or "Hide Animation Panel" or "Camera View" or "Reset Camera" or
        "Screen Mode" or "Model Viewer" or "Mixed Reality" or "Standard Screen Mode" or
        "Full Screen Mode" or "Full Screen Mode with Panels" or "Exclusive Full Screen Mode" => Family.Viewer,
        _ => Family.Unknown
    };

    internal static string? Context((string Text,float Confidence) first,
        (string Text,float Confidence) retry,Rectangle ink,List<LabelPatch> dst)
    {
        if(dst.Count==0 || ink.Height is <3 or >10 || ink.Width<16) return null;
        var a=Choose(first,ink,dst);
        var b=Choose(retry,ink,dst);
        if(a.Text!=null && b.Text!=null && a.Text!=b.Text) return null;
        if(a.Text!=null && a.Text==b.Text && !string.Equals(first.Text,retry.Text,StringComparison.OrdinalIgnoreCase))
            return a.Text;
        if(a.Strong || b.Strong)return a.Text??b.Text;
        return null;
    }

    static (string? Text,bool Strong) Choose((string Text,float Confidence) read,Rectangle ink,List<LabelPatch> dst)
    {
        var (s,c)=read;
        if(string.IsNullOrEmpty(s)||!float.IsFinite(c)||c<.61f||c>1||s.Length is <10 or >52 ||
           ink.Width < s.Length*ink.Height*.24f || ink.Width > s.Length*ink.Height*.92f)return default;
        // A single punctuation speck after a word is common. Do not remove
        // punctuation within a word (paths, extensions and identifiers).
        s=s.Trim(' ');
        int specks=0;
        for(int i=0;i<s.Length;i++)
        {
            if(s[i]==' ')continue;
            if((s[i]=='.'||s[i]==',')&&i>1&&i+1<s.Length&&s[i+1]==' '&&++specks==1)continue;
            if((s[i]=='+'||s[i]=='=')&&i>0&&i+1<s.Length&&s[i-1]==' '&&s[i+1]==' ')continue;
            if(!char.IsAsciiLetter(s[i])||(i>0&&char.IsAsciiLetterLower(s[i-1])&&char.IsAsciiLetterUpper(s[i])))
                return default;
        }
        if(specks>0)s=s.Replace(". "," ").Replace(", "," ");
        string[] words=s.ToLowerInvariant().Split(' ');
        if(words.Length<2||words.Any(w=>w.Length==0 || w is "not" or "no" or "never" or "disable" or "without"))return default;
        Label? best=null;
        int cost=int.MaxValue,other=int.MaxValue;
        // Compete against the entire lexicon, not just commands from the
        // neighbouring label's family. Context must never force a bad match.
        foreach(var label in ByWords[words.Length])
        {
            int n=label.Text.Length;
            if(Math.Abs(s.Length-n)*5>n || n<14)continue;
            int edits=0;
            for(int i=0;i<words.Length && edits<other;i++)
                edits+=Distance(words[i],label.Words[i]);
            if(edits<cost){other=cost;cost=edits;best=label;}
            else if(edits<other)other=edits;
        }
        if(best==null||other-cost<2||cost*100>best.Text.Length*45)return default;
        // Clear English with a large mismatch is probably a different command.
        if(c>=.93f && cost*5>best.Text.Length)return default;
        var group=Group(best.Text);
        if(group==Family.Unknown)return default;
        int peers=0;
        foreach(var p in dst)
        {
            if(p.SourceGlyphs==best.Text)return default;
            if(Group(p.SourceGlyphs)!=group||p.Box.IntersectsWith(ink))continue;
            int em=Math.Max(ink.Height,p.Box.Height);
            if(em>Math.Min(ink.Height,p.Box.Height)*2||Math.Abs(p.Box.Top-ink.Top)>40*em||
               Math.Abs(p.Box.Left-ink.Left)>64*em)continue;
            peers++;
        }
        if(peers==0)return default;

        bool longCaption=best.Text.Length>=27 && other-cost>=6 && cost*100<=best.Text.Length*43;
        int pairs=0,supported=0,damaged=0;
        for(int i=0;i<words.Length;i++)
        {
            string src=words[i],target=best.Words[i];
            if(src!=target)
            {
                if(target=="+")
                {
                    if(src is not ("=" or "a"))return default;
                }
                else if(Vocabulary.Contains(src)||src.Contains('=')||src.Contains('+')||
                    (i==0 && target is ("show" or "hide" or "enable" or "disable")))return default;
                else if(Distance(src,target)*3>target.Length*2+2 && (!longCaption || ++damaged>1))
                    return default;
            }
            int here=0;
            for(int k=0;k+1<target.Length;k++)
                if(src.AsSpan().IndexOf(target.AsSpan(k,2))>=0)here++;
            if(here>0)supported++;
            pairs+=here;
        }
        int len=best.Text.Length;
        if(supported<2 || (pairs*5<len && !(longCaption && supported>=3 && pairs>=5)))return default;
        // Shorter or damaged labels need two decodes. A single pass must
        // retain several adjacent letters in multiple words and win clearly.
        bool strong=c>=.74f&&cost*100<=len*40&&other-cost>=3&&pairs*4>=len&&
                    (peers>=2||cost*100<=len*33||supported>=3);
        if(c>=.80f && longCaption && supported>=3 && pairs>=5 && cost*100<=len*40)strong=true;
        return (best.Text,strong);
    }

    // One row of Levenshtein, bounded by the fixed label vocabulary.
    static int Distance(string a,string b)
    {
        if (a==b) return 0;
        Span<int> row=stackalloc int[b.Length+1];
        for (int j=0;j<=b.Length;j++) row[j]=j;
        for (int i=0;i<a.Length;i++)
        {
            int diag=row[0];
            row[0]=i+1;
            for (int j=1;j<=b.Length;j++)
            {
                int prev=row[j];
                row[j]=Math.Min(Math.Min(row[j-1],prev)+1,diag+(a[i]==b[j-1]?0:1));
                diag=prev;
            }
        }
        return row[b.Length];
    }

    internal static void Tests(Action<bool,string> require)
    {
        TinyRegions.Tests(require);
        static string? Read(string s,float c=.94f) => Repair(s,c,new Rectangle(5,8,3*s.Length,6));
        require(Read("Use regular engressions")=="Use regular expressions","tiny regex");
        require(Read("Match all ocoumences")=="Match all occurrences","tiny match");
        require(Read("Copen Clplcwd hitory",.68f)=="Open Clipboard history","tiny clipboard");
        require(Read("Captare a scuanbot",.76f)=="Capture a screenshot","tiny screenshot");
        require(Read("Applied wciables",.85f)=="Applied variables","tiny variables");
        require(Read("Excksive Full Screen Mode")=="Exclusive Full Screen Mode","tiny screen mode");
        require(Read("Zoom in")=="Zoom In" && Read("Keyboard Manager")=="Keyboard Manager","tiny literal");
        require(Read("Filename + extension")=="Filename + extension","tiny exact filename option");
        require(Read("Resize the original pictures (don't create copies)")!=null,"tiny exact punctuation");
        require(Read("Open Clipboard history",.55f)==null && Read("Small",float.NaN)==null,"tiny confidence");
        require(Repair("Image Resizer",.98f,new Rectangle(0,0,180,4))==null,"tiny box");
        static LabelPatch Peer(string s) => new(new Rectangle(5,5,50,5),s,Color.Black,
            Array.Empty<(int,int,int)>(),Array.Empty<(int,int,int)>());
        var shortcuts=new List<LabelPatch>{Peer("Open Clipboard history"),Peer("Capture a screenshot")};
        var b=new Rectangle(8,18,53,4);
        require(Context(("Dompley and bibe the lnihup",.81f),("Dopley and bube the dnicthup",.85f),
            b,shortcuts)=="Display and hide the desktop","tiny related desktop shortcut");
        require(Context(("Laan eore arut Camyhsend Masaper",.68f),("Laan eore aeut Cayhsend Maaser",.72f),
            new Rectangle(8,18,64,4),new(){Peer("Keyboard Manager")})=="Learn more about Keyboard Manager",
            "tiny related keyboard help");
        require(Context(("Laan eore arut Camyhsend Masaper",.68f),default,new Rectangle(8,18,64,4),
            new(){Peer("Keyboard Manager")})==null,"tiny weak single read");
        require(Context(("Foerfoyr Protle",.86f),("Forerfoyr Profle",.91f),new Rectangle(6,22,33,4),
            new(){Peer("Applied variables")})=="PowerToys profile","tiny profile context");
        require(Context(("Fietane a exfanion",.76f),("Fename = exferion",.81f),new Rectangle(6,22,44,4),
            new(){Peer("Match all occurrences")})=="Filename + extension","tiny file filter context");
        require(Context(("Dompley and bibe the lnihup",.81f),("Dopley and bube the dnicthup",.85f),
            b,new(){Peer("Applied variables")})==null,"tiny reject unrelated context");
        require(Context(("Display and hide the mailbox",.99f),default,b,shortcuts)==null,
            "tiny do not replace legible foreign labels");
        require(Context(("Open.File Explorer",.95f),default,b,shortcuts)==null &&
            Context(("Open File Explorer2",.98f),default,b,shortcuts)==null &&
            Context(("Opes Sewh",.75f),("Opes Senh",.71f),b,shortcuts)==null,"tiny context reject identifiers");
        require(Context(("Open File Explorer",.95f),("Open Run dialog box",.95f),b,shortcuts)==null,
            "tiny context reject conflicting readings");
        foreach (var s in new[]{"Open Clipboard history 2","C:\\Open Settings","Open Settings.exe",
            "Keyboard_Manager","UserName Settings","KeyBoard Manager","Case nsensitive","DELL U3421WE 2","Sharp Built-in Display 1",
            "OpenClipboard history","Open Clipboard history Close","Show All Panel Hide",
            "Open Проект","Opes Sewh","Stats and Sh","lIIlllll OOOOOOO","Open ia Soing"})
            require(Read(s)==null,"tiny reject "+s);
    }
}
