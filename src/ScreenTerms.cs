namespace LocalLens;

internal static class ScreenTerms
{
    // Preserve technical keys verbatim. Ordinary English and dictionary-backed
    // option values are still translated. No speculative rewriting of digits.
    internal static bool Identifier(string s){
        if(s.Length is <5 or >128||s.Contains(' '))return false;
        int camel=0;
        for(int i=0;i<s.Length;i++){
            char c=s[i];
            if(!(char.IsAsciiLetterOrDigit(c)||c is '_' or '.'))return false;
            if(i>0&&char.IsAsciiLetterLower(s[i-1])&&char.IsAsciiLetterUpper(c))camel++;
        }
        return camel>0&&(char.IsAsciiLetterLower(s[0])||camel>=2)||s.Contains('_');
    }

    // Closed grammar for damage lists. Unknown subjects, mixed form, modifiers
    // or a missing term cause the *whole* rule to be skipped.
    static readonly Dictionary<string,string> Units=new(StringComparer.OrdinalIgnoreCase){
        ["skeletons"]="Скелеты",["zombies"]="Зомби",["ghosts"]="Призраки",
        ["dragons"]="Драконы",["golems"]="Големы",["undead"]="Мертвецы",
        ["undead units"]="Бойцы нежити",["goblins"]="Гоблины",["trolls"]="Тролли",
        ["elves"]="Эльфы",["orcs"]="Орки",["knights"]="Рыцари",["spirits"]="Духи",
        ["demons"]="Демоны",["dwarves"]="Гномы",["giants"]="Великаны",
        ["enemies"]="Враги",["these units"]="Эти бойцы",["all units"]="Все бойцы",
        ["they"]="Они",["these creatures"]="Эти существа",["monsters"]="Монстры"
    };
    static string? Damage(string text){
        return text.Trim().ToLowerInvariant() switch{
            "piercing" or "pierce"=>"колющему","bladed" or "blade" or "slashing"=>"рубящему",
            "impact" or "blunt" or "crushing"=>"дробящему","arcane" or "magical"=>"магическому",
            "cold" or "ice" or "cold-based"=>"ледяному","fire" or "fire-based"=>"огненному",
            "lightning" or "electric"=>"электрическому","holy"=>"святому","physical"=>"физическому",
            "poison"=>"ядовитому","ranged"=>"дальнобойному","dark"=>"тёмному",_=>null
        };
    }
    static string? Trait(string clause){
        string prefix;
        if(clause.StartsWith("resistant to ",StringComparison.OrdinalIgnoreCase)){prefix="устойчивы к ";clause=clause[13..];}
        else if(clause.StartsWith("vulnerable to ",StringComparison.OrdinalIgnoreCase)){prefix="уязвимы к ";clause=clause[14..];}
        else if(clause.StartsWith("immune to ",StringComparison.OrdinalIgnoreCase)){prefix="невосприимчивы к ";clause=clause[10..];}
        else return null;
        if(clause.EndsWith(" attacks",StringComparison.OrdinalIgnoreCase))clause=clause[..^8];
        else if(clause.EndsWith(" damage",StringComparison.OrdinalIgnoreCase))clause=clause[..^7];
        else return null;
        var terms=clause.Replace(", and ",", ",StringComparison.OrdinalIgnoreCase)
            .Replace(" and ",", ",StringComparison.OrdinalIgnoreCase).Split(',').Select(Damage).ToArray();
        if(terms.Length is <1 or >6||terms.Any(x=>x==null)||terms.Distinct().Count()!=terms.Length)return null;
        return prefix+(terms.Length==1?terms[0]:string.Join(", ",terms[..^1])+" и "+terms[^1])+" урону";
    }
    internal static string? Combat(string source){
        if(source.Length is <23 or >300||!source.Contains(" are ",StringComparison.OrdinalIgnoreCase))return null;
        var words=source.Trim().TrimEnd('.').Split(" are ",2,StringSplitOptions.TrimEntries);
        if(words.Length!=2||!Units.TryGetValue(words[0],out string? unit))return null;
        var clauses=words[1].Split(" but ",2,StringSplitOptions.TrimEntries);
        string? first=Trait(clauses[0].TrimEnd(','));
        if(first==null)return null;
        if(clauses.Length==1)return unit+" "+first+".";
        var second=Trait(clauses[1].StartsWith("are ")?clauses[1][4..]:clauses[1]);
        if(second==null||second==first)return null;
        return unit+" "+first+", но "+second+".";
    }
    internal static bool HasEcho(string s){
        string? prev=null,earlier=null;
        foreach(var word in s.Split([' ',',','.','!','?',':',';'],StringSplitOptions.RemoveEmptyEntries)){
            if(word.Length>=3&&(word.Equals(prev,StringComparison.OrdinalIgnoreCase)||
               (prev is "и" or "или" or "а")&&word.Equals(earlier,StringComparison.OrdinalIgnoreCase)))return true;
            earlier=prev;prev=word;
        }
        return false;
    }
}