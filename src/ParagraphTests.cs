using System.Drawing;

namespace LocalLens;

internal static class ParagraphTests
{
    static Paragraphs.Row R(int id, string text, int x, int y, int w, int h = 17, int ink = 0x202020)
        => new Paragraphs.Row(id, text, new Rectangle(x, y, w, h), ink);

    static Paragraphs.Row Box(int id, string text, int x, int y, int w, int h = 17)
        => new Paragraphs.Row(id, text, new Rectangle(x, y, w, h), 0x202020);

    static Paragraphs.Row[] TwoLines(string a, string b, int x = 100, int y = 100, int wa = 600, int wb = 300)
        => new[] { R(1, a, x, y, wa), R(2, b, x, y + 31, wb) };

    internal static void Run(Action<bool, string> require)
    {
        if (require is null) return;

        // Positive: the real long-first-line / short-last-line paragraph.
        string skeleton1 = "Skeletons are resistant to piercing, bladed and cold-based attacks but are vulnerable to";
        string skeleton2 = "impact, fire, and arcane attacks.";
        var skeletonRows = new List<Paragraphs.Row>
        {
            R(11, skeleton2, 100, 231, 290, 17, 0x242424),
            R(10, skeleton1, 100, 200, 620)
        };
        var sk = Paragraphs.Group(skeletonRows);
        require(sk.Count == 1 && sk[0].Ids.Length == 2 && sk[0].Ids[0] == 10 && sk[0].Ids[1] == 11,
            "long first line joins short last line in reading order");
        require(sk.Count == 1 && sk[0].Source == skeleton1 + " " + skeleton2,
            "paragraph source preserves every word and the final punctuation");

        // Positive: a three-word last line is accepted.
        string until1 = "The expedition followed the river through the dense forest until";
        string until2 = "the weather changed.";
        var shortLast = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(1, until2, 40, 431, 180),
            R(2, until1, 40, 400, 620)
        });
        require(shortLast.Count == 1 && shortLast[0].Ids.Length == 2 &&
            shortLast[0].Source == until1 + " " + until2,
            "three-word last line is not discarded as too short");

        // Positive: hyphenated line break is rejoined; compound hyphen is kept.
        string hy1 = "The documentation describes the configu-";
        string hy2 = "ration options for every supported device.";
        var hy = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(21, hy2, 60, 531, 430),
            R(20, hy1, 60, 500, 560)
        });
        require(hy.Count == 1 && hy[0].Source == "The documentation describes the configuration options for every supported device.",
            "lowercase soft line-break hyphenation is removed");
        string compound1 = "The museum displays an Anglo-";
        string compound2 = "Saxon collection of rare artifacts.";
        var compound = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(22, compound1, 60, 600, 420),
            R(23, compound2, 60, 631, 430)
        });
        require(compound.Count == 1 && compound[0].Source.Contains("Anglo-Saxon", StringComparison.Ordinal),
            "capitalized compound keeps its hyphen");

        // Positive: identifiers and numbers survive dehyphenated joining.
        string id1 = "Set max_retries to 5 before starting the";
        string id2 = "background worker for each account.";
        var ids = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(31, id1, 70, 700, 540),
            R(32, id2, 70, 731, 430)
        });
        require(ids.Count == 1 && ids[0].Source == id1 + " " + id2 &&
            ids[0].Source.Contains("max_retries", StringComparison.Ordinal) &&
            ids[0].Source.Contains(" 5 ", StringComparison.Ordinal),
            "identifiers and numeric literals are preserved in source");

        // Positive: strongly centred prose (same centres, substantial widths).
        var centered = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(70, "The ancient bridge connects the northern village with the", 350, 100, 500),
            R(71, "southern valley and carries travelers across the river", 320, 131, 560),
            R(72, "throughout the year.", 470, 162, 260)
        });
        require(centered.Count == 1 && centered[0].Ids.Length == 3 &&
            centered[0].Ids[0] == 70 && centered[0].Ids[1] == 71 && centered[0].Ids[2] == 72,
            "centred prose with aligned centres and wide lines groups");

        // False matches: short menu/button labels.
        var menu = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(100, "Open File", 100, 100, 100),
            R(101, "Save As", 100, 131, 90)
        });
        require(menu.Count == 0, "short menu labels do not form a paragraph");
        var buttons = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(102, "Save All Changes", 100, 100, 190),
            R(103, "Discard All Edits", 100, 131, 180)
        });
        require(buttons.Count == 0, "title-case buttons are rejected");

        // False matches: list markers, code, different colour/height/gap/alignment.
        var list = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(110, "\u2022 The northern trail follows the ridge for several", 100, 100, 560),
            R(111, "kilometres before descending into the valley.", 100, 131, 460)
        });
        require(list.Count == 0, "bullet-marked list rows are not grouped");
        var numbered = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(112, "1. The first option enables automatic updates for every", 100, 100, 580),
            R(113, "2. The second option disables background synchronization.", 100, 131, 600)
        });
        require(numbered.Count == 0, "numbered list items are not grouped");
        var code = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(120, "var total = items.Count();", 100, 100, 260),
            R(121, "return total;", 100, 131, 130)
        });
        require(code.Count == 0, "code rows are rejected");

        var inkRows = new List<Paragraphs.Row>
        {
            R(130, "The northern valley receives heavy snowfall during the winter", 100, 100, 620, 17, 0x202020),
            R(131, "months and remains cold until spring arrives.", 100, 131, 380, 17, 0xC02020)
        };
        require(Paragraphs.Group(inkRows).Count == 0, "different ink colour families do not join");

        var heightRows = new List<Paragraphs.Row>
        {
            R(132, "The northern valley receives heavy snowfall during the winter", 100, 100, 620, 17),
            R(133, "months and remains cold until spring arrives.", 100, 131, 380, 25)
        };
        require(Paragraphs.Group(heightRows).Count == 0, "different line heights do not join");

        var gapRows = new List<Paragraphs.Row>
        {
            R(134, "The northern valley receives heavy snowfall during the winter", 100, 100, 620),
            R(135, "months and remains cold until spring arrives.", 100, 190, 380)
        };
        require(Paragraphs.Group(gapRows).Count == 0, "distant rows do not join");

        var misaligned = new List<Paragraphs.Row>
        {
            R(136, "The northern valley receives heavy snowfall during the winter", 100, 100, 520),
            R(137, "months and remains cold until spring arrives.", 128, 131, 260)
        };
        require(Paragraphs.Group(misaligned).Count == 0, "misaligned rows do not join");

        // False matches: standalone title before prose; complete sentences.
        string titlePara1 = "The installation process copies all required files to the";
        string titlePara2 = "selected destination folder on your computer.";
        var title = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(140, "System Requirements Overview", 100, 100, 260),
            R(141, titlePara1, 100, 131, 560),
            R(142, titlePara2, 100, 162, 430)
        });
        require(title.Count == 1 && title[0].Ids.Length == 2 && title[0].Ids[0] == 141 && title[0].Ids[1] == 142,
            "standalone title is excluded while the following paragraph groups");

        var sentences = new List<Paragraphs.Row>
        {
            R(143, "The application saves all open documents automatically.", 100, 200, 540),
            R(144, "Users can restore previous versions from the history panel.", 100, 231, 560)
        };
        require(Paragraphs.Group(sentences).Count == 0,
            "separate complete sentences with capital starts are not joined");

        // Columns: interleaved rows in two columns produce two disjoint groups.
        string l1 = "The northern library holds thousands of rare manuscripts that";
        string l2 = "were carefully preserved by the staff for future generations of";
        string l3 = "students and independent researchers.";
        string r1 = "Modern laboratories on the southern campus analyze mineral";
        string r2 = "samples collected during the annual expedition to the mountains";
        string r3 = "each summer without exception.";
        var columns = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(53, l3, 40, 162, 250),
            R(60, r1, 520, 100, 360),
            R(50, l1, 40, 100, 350),
            R(62, r3, 520, 162, 220),
            R(52, l2, 40, 131, 370),
            R(61, r2, 520, 131, 370)
        });
        bool hasLeft = false, hasRight = false;
        foreach (var b in columns)
        {
            if (b.Ids.Length == 3 && b.Ids[0] == 50 && b.Ids[1] == 52 && b.Ids[2] == 53) hasLeft = true;
            if (b.Ids.Length == 3 && b.Ids[0] == 60 && b.Ids[1] == 61 && b.Ids[2] == 62) hasRight = true;
        }
        require(columns.Count == 2 && hasLeft && hasRight,
            "separate columns group independently without crossed rows");

        // Multilingual rows stay out of English paragraph grouping.
        var multilingual = new List<Paragraphs.Row>
        {
            R(160, "Скелеты устойчивы к колющим, рубящим и холодным атакам,", 100, 100, 600),
            R(161, "но уязвимы к огню и магии.", 100, 131, 340),
            R(162, "古代桥梁连接着北方的村庄和南方的山谷，", 100, 200, 500),
            R(163, "同时也承载着来往的旅人。", 100, 231, 300),
            R(164, "Die Skelette sind widerstandsfähig gegen Stichwaffen", 100, 300, 600),
            R(165, "und anfällig für Feuer und Arkanangriffe.", 100, 331, 430)
        };
        require(Paragraphs.Group(multilingual).Count == 0,
            "Russian, CJK and non-English Latin rows are not grouped as English prose");

        // Scale and bounds: only 160 rows are examined; groups are disjoint and bounded.
        var many = new List<Paragraphs.Row>();
        for (int i = 0; i < 100; i++)
        {
            int y = i * 1000;
            many.Add(R(1000 + i * 2, "Engineers inspected the damaged bridge before the evening", 60, y, 520));
            many.Add(R(1001 + i * 2, "the storm arrived.", 60, y + 31, 130));
        }
        var scaled = Paragraphs.Group(many);
        var seen = new HashSet<int>();
        bool disjoint = true, bounded = true;
        foreach (var b in scaled)
        {
            if (b.Ids.Length < 2 || b.Ids.Length > 4 || b.Source.Length > 300) bounded = false;
            foreach (int id in b.Ids)
                if (!seen.Add(id)) disjoint = false;
        }
        require(scaled.Count == 80, "row cap processes at most 160 rows of the scale fixture");
        require(disjoint && bounded, "scale groups are disjoint and stay within line and character caps");
        require(seen.Contains(1000) && !seen.Contains(1160),
            "rows after the 160-row cap are not consumed");

        string tooLong1 = string.Join(" ", Enumerable.Repeat("carefully", 25)) + " and the";
        string tooLong2 = "remaining sections of the report describe the expected costs and benefits for each district.";
        var capped = Paragraphs.Group(new List<Paragraphs.Row>
        {
            R(170, tooLong1, 100, 100, 700),
            R(171, tooLong2, 100, 131, 650)
        });
        require(capped.Count == 0, "a block exceeding 300 source characters is not formed");

        // Reflow: translated paragraph onto two unequal source boxes.
        string skeletonSource = skeleton1 + " " + skeleton2;
        string skeletonRu = "Скелеты устойчивы к колющим, рубящим и холодным атакам, но уязвимы к огню и магии.";
        var reflowRows = new List<Paragraphs.Row>
        {
            new(1, skeleton1, new Rectangle(100, 200, 700, 17), 0x202020),
            new(2, skeleton2, new Rectangle(100, 231, 300, 17), 0x202020)
        };
        var laid = Paragraphs.Reflow(skeletonSource, skeletonRu, reflowRows);
        require(laid is not null && laid.Length == 2 &&
            !string.IsNullOrWhiteSpace(laid[0]) && !string.IsNullOrWhiteSpace(laid[1]) &&
            string.Join(" ", laid) == skeletonRu,
            "reflow uses both unequal-width boxes and preserves every translated word");

        // Reflow: three boxes, another source paragraph, all words once.
        string bridge1 = "The ancient bridge connects the northern village with the";
        string bridge2 = "southern valley and carries travelers across the river";
        string bridge3 = "throughout the year.";
        string bridgeRu = "Древний мост соединяет северную деревню с южной долиной и переносит путников через реку круглый год.";
        var bridgeRows = new List<Paragraphs.Row>
        {
            new(10, bridge1, new Rectangle(100, 100, 500, 17), 0x202020),
            new(11, bridge2, new Rectangle(100, 131, 480, 17), 0x202020),
            new(12, bridge3, new Rectangle(100, 162, 170, 17), 0x202020)
        };
        var bridgeLay = Paragraphs.Reflow(bridge1 + " " + bridge2 + " " + bridge3, bridgeRu, bridgeRows);
        require(bridgeLay is not null && bridgeLay.Length == 3 &&
            string.Join(" ", bridgeLay) == bridgeRu,
            "three-row reflow splits a translation exactly once across all boxes");

        // Reflow: numbers and identifiers must survive; optional garbage cells are rejected.
        string valueSource = "The value is 42 and the limit is 7.";
        string valueRu = "Значение равно 42, а предел равен 7.";
        var roomy = new List<Paragraphs.Row>
        {
            Box(1, "", 100, 100, 520),
            Box(2, "", 100, 131, 320)
        };
        var valueLay = Paragraphs.Reflow(valueSource, valueRu, roomy);
        require(valueLay is not null && valueLay.Length == 2 &&
            string.Join(" ", valueLay) == valueRu,
            "reflow keeps numbers in a valid translation");
        require(Paragraphs.Reflow(valueSource,
            "Значение равно 42, а предел равен.", roomy) is null,
            "reflow rejects a translation that loses a number");
        require(Paragraphs.Reflow("The value is 42.", "Значение равно 42 и 42.", roomy) is null,
            "reflow rejects duplicated numbers");

        string identSource = "Set max_retries to 5 before starting the worker.";
        string identRu = "Установите max_retries в 5 перед запуском обработчика.";
        var identLay = Paragraphs.Reflow(identSource, identRu,
            new List<Paragraphs.Row> { Box(1, "", 100, 100, 700), Box(2, "", 100, 131, 350) });
        require(identLay is not null && string.Join(" ", identLay) == identRu,
            "reflow preserves identifiers and numbers together");
        require(Paragraphs.Reflow(identSource,
            "Установите в 5 перед запуском обработчика.", roomy) is null,
            "reflow rejects a translation that drops an identifier");

        // Reflow: control glyphs, repeats, wrong languages and gibberish.
        string genericSource = "Damage is dealt to every nearby creature.";
        require(Paragraphs.Reflow(valueSource, "Значение \u0007равно 42.", roomy) is null,
            "reflow rejects control glyphs");
        require(Paragraphs.Reflow(valueSource, "Значение \u200Bравно 42.", roomy) is null,
            "reflow rejects zero-width format glyphs");
        require(Paragraphs.Reflow(genericSource, "Урон и урон.", roomy) is null,
            "reflow rejects repeated x и x nonsense");
        require(Paragraphs.Reflow(genericSource, "Урон урон нанесён врагу.", roomy) is null,
            "reflow rejects adjacent duplicate words");
        require(Paragraphs.Reflow(genericSource, "The damage is applied to the target.", roomy) is null,
            "reflow rejects an untranslated English answer");
        require(Paragraphs.Reflow(genericSource, "Скелети стійкі до колючих та рубячих атак.", roomy) is null,
            "reflow rejects non-Russian Cyrillic text");
        require(Paragraphs.Reflow(genericSource, "Привет @@@@@@@@@@@@ мир.", roomy) is null,
            "reflow rejects symbol-heavy garbage");
        require(Paragraphs.Reflow("The ancient runes were impossible to read.", "бвгджз клмнпр.", roomy) is null,
            "reflow rejects vowelless gibberish");

        // Reflow: long words and counts are bounded.
        require(Paragraphs.Reflow("The lengthy administrative title is impossible to translate briefly.",
            "Высокопревосходительство невозможно.",
            new List<Paragraphs.Row> { Box(1, "", 100, 100, 20), Box(2, "", 100, 131, 500) }) is null,
            "reflow rejects a word wider than the first box");
        require(Paragraphs.Reflow("The value is 42.", "Значение 42.",
            new List<Paragraphs.Row> { Box(1, "", 100, 100, 500), Box(2, "", 100, 131, 300), Box(3, "", 100, 162, 200) }) is null,
            "reflow rejects too few words for the number of boxes");

        var tooManyBoxes = new List<Paragraphs.Row>();
        for (int i = 0; i < 161; i++) tooManyBoxes.Add(Box(i, "", 0, i * 30, 500));
        require(Paragraphs.Reflow(genericSource, "Урон нанесён каждому существу рядом.", tooManyBoxes) is null,
            "reflow enforces the 160-row workload cap");
        require(Paragraphs.Reflow(genericSource, new string('а', 1300), roomy) is null,
            "reflow enforces a translated-text size cap");
    }
}
