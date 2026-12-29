namespace AniSprinkles.UnitTests;

public class DescriptionParserTests
{
    [Test]
    public void Parse_Null_ReturnsEmpty()
    {
        var result = DescriptionParser.Parse(null);
        Assert.That(result.Stats, Is.Empty);
        Assert.That(result.Prose, Is.EqualTo(string.Empty));
    }

    [Test]
    public void Parse_PureProse_ReturnsAsProse()
    {
        var result = DescriptionParser.Parse("She was born in a dairy farm.\nShe became a mangaka.");
        Assert.That(result.Stats, Is.Empty);
        Assert.That(result.Prose, Does.Contain("dairy farm"));
    }

    [Test]
    public void Parse_LuffyShape_ExtractsStatRowsAndProse()
    {
        var input = """
            __Height:__ 172 cm
            __Affiliations:__ ~!Straw Hat Pirates (Captain); Four Emperors!~
            __Devil Fruit:__ Gomu Gomu no Mi
            ~!__True Devil Fruit:__ Hito Hito no Mi Model: Nika!~
            __Bounty:__ ~!3,000,000,000!~

            Luffy is the captain of the Straw Hat Pirates.
            """;

        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats.Count, Is.EqualTo(5));

        Assert.That(result.Stats[0].Label, Is.EqualTo("Height"));
        Assert.That(result.Stats[0].Value, Is.EqualTo("172 cm"));
        Assert.That(result.Stats[0].IsRowSpoiler, Is.False);
        Assert.That(result.Stats[0].IsValueSpoiler, Is.False);

        Assert.That(result.Stats[1].Label, Is.EqualTo("Affiliations"));
        Assert.That(result.Stats[1].Value, Is.EqualTo("Straw Hat Pirates (Captain); Four Emperors"));
        Assert.That(result.Stats[1].IsRowSpoiler, Is.False);
        Assert.That(result.Stats[1].IsValueSpoiler, Is.True);

        Assert.That(result.Stats[2].Label, Is.EqualTo("Devil Fruit"));

        Assert.That(result.Stats[3].Label, Is.EqualTo("True Devil Fruit"));
        Assert.That(result.Stats[3].Value, Is.EqualTo("Hito Hito no Mi Model: Nika"));
        Assert.That(result.Stats[3].IsRowSpoiler, Is.True);

        Assert.That(result.Stats[4].Label, Is.EqualTo("Bounty"));
        Assert.That(result.Stats[4].IsValueSpoiler, Is.True);

        Assert.That(result.Prose, Does.Contain("Luffy is the captain"));
    }

    [Test]
    public void Parse_BlankLineEndsStats_ProseAfterIsCollected()
    {
        var input = "__Height:__ 172 cm\n\nThe rest is prose.\n__This:__ is not a stat row anymore.";
        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats, Has.Exactly(1).Items);
        Assert.That(result.Stats[0].Label, Is.EqualTo("Height"));
        // Once prose starts, subsequent stat-shaped lines stay in prose to avoid splitting context.
        Assert.That(result.Prose, Does.Contain("The rest is prose"));
        Assert.That(result.Prose, Does.Contain("__This:__"));
    }

    [Test]
    public void Parse_NonStatLineFirst_AllGoesToProse()
    {
        var input = "Just some prose.\n__Trailing:__ stat that won't be extracted.";
        var result = DescriptionParser.Parse(input);
        Assert.That(result.Stats, Is.Empty);
        Assert.That(result.Prose, Does.Contain("Just some prose"));
        Assert.That(result.Prose, Does.Contain("__Trailing:__"));
    }

    [Test]
    public void Parse_LabelWithSpaces_IsAccepted()
    {
        var result = DescriptionParser.Parse("__Devil Fruit Type:__ Paramecia");
        Assert.That(result.Stats, Has.Exactly(1).Items);
        Assert.That(result.Stats[0].Label, Is.EqualTo("Devil Fruit Type"));
    }

    [Test]
    public void Parse_EmptyLabel_DropsTheLine()
    {
        var result = DescriptionParser.Parse("__:__ value");
        Assert.That(result.Stats, Is.Empty);
        Assert.That(result.Prose, Does.Contain("__:__ value"));
    }

    [Test]
    public void Parse_BoldOnlyNoColon_IsProse()
    {
        // __Some bold text__ without a colon shouldn't be parsed as a stat.
        var result = DescriptionParser.Parse("__Some bold text__\nNot a stat row.");
        Assert.That(result.Stats, Is.Empty);
        Assert.That(result.Prose, Does.Contain("__Some bold text__"));
    }

    [Test]
    public void Parse_LabelWithTheColonOutsideTheUnderscores_IsStillAStatRow()
    {
        // Character 17's real shape. AniList editors write the label both ways, and only
        // __Label:__ parsed — so __Height__: failed on the *first* line, which latches foundProse
        // and stops stat parsing for the rest of the description. The valid __Family:__ row below
        // it was lost too, and the whole stat card disappeared into the prose. 5 of 200 sampled
        // characters and staff open this way, Naruto, Sasuke, Kurapika and Joseph Joestar included.
        var input = "__Height__: 145-180 cm\n"
            + "__Family:__ ~!Minato (father)!~\n"
            + "\n"
            + "Born in Konohagakure.";

        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats.Count, Is.EqualTo(2));
        Assert.That(result.Stats[0].Label, Is.EqualTo("Height"));
        Assert.That(result.Stats[0].Value, Is.EqualTo("145-180 cm"));
        Assert.That(result.Stats[1].Label, Is.EqualTo("Family"));
        Assert.That(result.Stats[1].IsValueSpoiler, Is.True);
        Assert.That(result.Prose, Is.EqualTo("Born in Konohagakure."));
    }

    [Test]
    public void Parse_BoldRunWithNoColonEitherSideOfTheUnderscores_IsStillProse()
        // The guard on the above: widening the pattern must not start treating an ordinary bold
        // run as a stat row.
        => Assert.That(DescriptionParser.Parse("__Some bold text__\nNot a stat row.").Stats, Is.Empty);

    [TestCase("**Height:** 157 cm")]
    [TestCase("**Height**: 157 cm")]
    public void Parse_LabelBoldedWithAsterisks_IsAStatRow(string line)
    {
        // Markdown's other bold. 15 of the 300 most-favourited characters and staff open their bio
        // this way (#238), Yuuji Itadori and Aoi Yuuki among them.
        var result = DescriptionParser.Parse(line + "\n\nProse.");

        Assert.That(result.Stats.Count, Is.EqualTo(1));
        Assert.That(result.Stats[0].Label, Is.EqualTo("Height"));
        Assert.That(result.Stats[0].Value, Is.EqualTo("157 cm"));
        Assert.That(result.Prose, Is.EqualTo("Prose."));
    }

    [Test]
    public void Parse_BothBoldSpellingsInOneBio_AreBothStatRows()
    {
        // Aoi Yuuki's real shape: the first line used to miss and take the second down with it.
        var result = DescriptionParser.Parse("**Height:** 145 cm (4'9\")\n__Agency:__ Aoni Production\n\nProse.");

        Assert.That(result.Stats.Select(s => s.Label), Is.EqualTo(["Height", "Agency"]));
    }

    [TestCase("**Some bold text**\nNot a stat row.")]
    [TestCase("**Bold** opens this sentence: it is prose.")]
    [TestCase("**Mismatched:__ markers")]
    [TestCase("__Mismatched:** markers")]
    public void Parse_AsteriskBoldThatIsNotALabel_IsStillProse(string input)
        => Assert.That(DescriptionParser.Parse(input).Stats, Is.Empty);

    [Test]
    public void Parse_SpoilerBlockSpanningTwoLines_KeepsBothRowsInStats()
    {
        // Character 40's real shape: AniList wraps two consecutive stat rows in one ~!…!~ block,
        // opening on one line and closing on the next. Handling only the single-line form made the
        // opening line fail to parse, which ended the stats section early and dropped every row
        // after it — including the un-spoilered Bounty — into the prose card.
        var input = "__Height:__ 172 cm\n"
            + "~!__True Devil Fruit:__ Hito Hito no Mi Model: Nika\n"
            + "__True Devil Fruit Type:__ Mythical Zoan!~\n"
            + "__Bounty:__ ~!3,000,000,000!~\n"
            + "\n"
            + "Luffy is the captain of the Straw Hat Pirates.";

        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats.Count, Is.EqualTo(4));

        Assert.That(result.Stats[1].Label, Is.EqualTo("True Devil Fruit"));
        Assert.That(result.Stats[1].Value, Is.EqualTo("Hito Hito no Mi Model: Nika"));
        Assert.That(result.Stats[1].IsRowSpoiler, Is.True);

        Assert.That(result.Stats[2].Label, Is.EqualTo("True Devil Fruit Type"));
        Assert.That(result.Stats[2].Value, Is.EqualTo("Mythical Zoan"));
        Assert.That(result.Stats[2].IsRowSpoiler, Is.True);

        // The block closed, so the row after it is read normally rather than as part of it.
        Assert.That(result.Stats[3].Label, Is.EqualTo("Bounty"));
        Assert.That(result.Stats[3].IsRowSpoiler, Is.False);
        Assert.That(result.Stats[3].IsValueSpoiler, Is.True);

        Assert.That(result.Prose, Is.EqualTo("Luffy is the captain of the Straw Hat Pirates."));
        Assert.That(result.Prose, Does.Not.Contain("True Devil Fruit"));
    }

    // ---- Labels, nesting and spoilers that outlive their line (#237) --------------------------------

    [TestCase("~!{Ending} __Status:__ Dead!~\n__B:__ 2")]
    [TestCase("~!{Ending}__Status:__ Dead\n!~\n__B:__ 2")]
    public void Parse_LabelledSpoilerRow_IsStillAStatWithoutItsLabel(string input)
    {
        // The label sits where the stat's own bold marker was expected, so the row used to fail to
        // parse and take every row after it into the prose.
        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats.Select(s => s.Label), Is.EqualTo(["Status", "B"]));
        Assert.That(result.Stats[0].Value, Is.EqualTo("Dead"));
        Assert.That(result.Stats[0].IsRowSpoiler, Is.True);
        Assert.That(result.Stats[1].IsRowSpoiler, Is.False);
        Assert.That(result.Prose, Is.Empty);
    }

    [Test]
    public void Parse_LabelledSpoilerValue_LosesItsLabel()
    {
        var stat = DescriptionParser.Parse("__Status:__ ~!{Ending} Dead!~").Stats.Single();

        Assert.That(stat.IsValueSpoiler, Is.True);
        Assert.That(stat.Value, Is.EqualTo("Dead"));
    }

    [Test]
    public void Parse_NestedSpoilerInsideABlock_DoesNotCloseTheBlock()
    {
        var result = DescriptionParser.Parse("~!__A:__ one ~!deep!~\n__B:__ two!~\n__C:__ three");

        Assert.That(result.Stats.Select(s => s.IsRowSpoiler), Is.EqualTo([true, true, false]));
        Assert.That(result.Stats[1].Value, Is.EqualTo("two"));
    }

    [TestCase("~!__A:__ one\n__B:__ two!~ more\n__C:__ three", "two more")]
    [TestCase("~!__A:__ one\n__B:__ two ~!{Deep} three!~!~\n__C:__ three", "two  three")]
    public void Parse_RowInsideABlock_CarriesNoMarkers(string input, string value)
    {
        // The whole row is hidden, so markers inside it have no job left and would show once revealed.
        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats.Select(s => s.IsRowSpoiler), Is.EqualTo([true, true, false]));
        Assert.That(SpoilerHtmlProcessor.Process(result.Stats[1].Value, reveal: true), Is.EqualTo(value));
    }

    [Test]
    public void Parse_ValueWithTwoSpoilers_IsNotOneBigSpoiler()
    {
        // Character 84769's shape. It starts with ~! and ends with !~, but they are different spoilers.
        var stat = DescriptionParser.Parse("__Born:__ ~!Floor!~ or ~!Tower!~").Stats.Single();

        Assert.That(stat.IsValueSpoiler, Is.False);
        Assert.That(stat.HasSpoiler, Is.True);
        Assert.That(stat.Value, Is.EqualTo("~!Floor!~ or ~!Tower!~"));
    }

    [Test]
    public void Parse_ValueWhoseSpoilerClosesOnALaterLine_BelongsToTheProse()
    {
        // Character 154749's shape. Split between a stat and the prose, neither half has both markers
        // and neither gets masked.
        var result = DescriptionParser.Parse("__Species:__ Human\n__Abilities:__~! Regrows\nHeals\n!~\n\nProse.");

        Assert.That(result.Stats.Select(s => s.Label), Is.EqualTo(["Species"]));
        Assert.That(result.Prose, Does.StartWith("__Abilities:__~! Regrows"));
        Assert.That(SpoilerHtmlProcessor.Process(result.Prose, reveal: false), Does.Not.Contain("Regrows").And.Not.Contain("Heals"));
    }

    [Test]
    public void Parse_SpoilerBlockThatRunsFromStatsIntoProse_StaysHiddenInTheProse()
    {
        // The opening marker leaves with the stat row, so the prose half needs one of its own.
        var result = DescriptionParser.Parse("~!__A:__ one\nSecret prose.!~\n\nPublic prose.");
        var hidden = SpoilerHtmlProcessor.Process(result.Prose, reveal: false);

        Assert.That(result.Stats.Single().IsRowSpoiler, Is.True);
        Assert.That(hidden, Does.Not.Contain("Secret"));
        Assert.That(hidden, Does.Contain("Public prose."));
        Assert.That(hidden, Does.Not.Contain("!~"));
    }

    [Test]
    public void Parse_SpoilerRowEndingInATilde_DoesNotMaskTheRowsAfterIt()
    {
        var result = DescriptionParser.Parse("~!__Alias:__ Nya~!~\n__Age:__ 19");

        Assert.That(result.Stats.Select(s => s.Value), Is.EqualTo(["Nya~", "19"]));
        Assert.That(result.Stats.Select(s => s.IsRowSpoiler), Is.EqualTo([true, false]));
    }

    [TestCase("Prose.")]
    [TestCase("Prose. ~!He dies!~ The end.")]
    public void Parse_ValueWithAnOpeningMarkerNothingCloses_IsAnOrdinaryStat(string prose)
    {
        var result = DescriptionParser.Parse($"__Catchphrase:__ Nyaa~!\n__Age:__ 19\n\n{prose}");

        Assert.That(result.Stats.Select(s => s.Value), Is.EqualTo(["Nyaa~!", "19"]));
        Assert.That(result.Stats.Any(s => s.HasSpoiler), Is.False);
        Assert.That(result.Prose, Is.EqualTo(prose));
    }

    [TestCase("~!__Status:__ Dead!~ (chapter 3)", "Dead (chapter 3)")]
    [TestCase("~!__Status:__ Dead!~.", "Dead.")]
    [TestCase("~!__Status:__ Dead!~!~", "Dead")]
    public void Parse_SpoilerRowWithTextAfterItsClose_StaysAHiddenStat(string row, string value)
    {
        var result = DescriptionParser.Parse($"{row}\n__Age:__ 19");

        Assert.That(result.Stats.Select(s => SpoilerHtmlProcessor.Process(s.Value, reveal: true)), Is.EqualTo([value, "19"]));
        Assert.That(result.Stats.Select(s => s.IsRowSpoiler), Is.EqualTo([true, false]));
        Assert.That(result.Prose, Is.Empty);
    }

    // Only one of the two open spoilers is ever closed, so all of it hides up to the last close, the
    // same as it would if the text had never been split into rows and prose.
    [TestCase("~!__A:__ one ~!two\nSecret one!~\nSecret two ~!three!~ after")]
    [TestCase("__A:__ ~!one ~!two\nSecret one!~ after")]
    // The inner spoiler opens with strikethrough on one line and closes on the next.
    [TestCase("~!__A:__ one ~!~~two\nSecret one~~!~ Secret two!~ after")]
    // Three levels: the markers put back must not read as closing each other.
    [TestCase("~!__A:__ one ~!two ~!three\nSecret.!~!~!~ after")]
    public void Parse_NestedSpoilerSplitAcrossLines_StaysHiddenInTheProse(string input)
    {
        var result = DescriptionParser.Parse(input);

        var hidden = SpoilerHtmlProcessor.Process(result.Prose, reveal: false);

        Assert.That(result.Stats.All(s => s.IsRowSpoiler), Is.True);
        Assert.That(hidden, Does.EndWith("[spoiler]</span> after"));
        Assert.That(hidden, Does.Not.Contain("Secret").And.Not.Contain("three"));
    }

    [TestCase("~!{Ending} __Status:__ Dead\nSecret prose.!~", "[Ending]")]
    [TestCase("~!{Ending} __Status:__ Dead\n__Age:__ 19 ~!{Inner} x\nSecret prose.!~!~", "[Ending]")]
    [TestCase("~!{First} __Status:__ Dead!~\n~!{Second} __Age:__ 19\nSecret prose.!~", "[Second]")]
    public void Parse_LabelledBlockThatRunsIntoProse_KeepsItsLabelThere(string input, string chip)
    {
        var hidden = SpoilerHtmlProcessor.Process(DescriptionParser.Parse(input).Prose, reveal: false);

        Assert.That(hidden, Does.Contain(chip).And.Not.Contain("Secret").And.Not.Contain("Inner"));
    }

    [TestCase("~!one ~!{Ending} two!~", "one  two")]
    [TestCase("~!one ~!{Ending} two!~ three!~", "one  two three")]
    public void Parse_ValueSpoilerWithAnotherInside_LosesEveryMarkerAndLabel(string value, string expected)
    {
        var stat = DescriptionParser.Parse($"__Status:__ {value}").Stats.Single();

        Assert.That(stat.IsValueSpoiler, Is.True);
        Assert.That(SpoilerHtmlProcessor.Process(stat.Value, reveal: true), Is.EqualTo(expected));
    }

    // "_Note:_secret" is not italic, so the text either side of a removed marker must not join up
    // before the Markdown has been read.
    [TestCase("__Status:__ ~!_Note:_~!secret!~!~")]
    [TestCase("~!__Status:__ _Note:_~!secret!~!~")]
    public void Parse_MarkdownNextToANestedMarker_StillRendersOnceRevealed(string input)
    {
        var stat = DescriptionParser.Parse(input).Stats.Single();

        Assert.That(SpoilerHtmlProcessor.Process(stat.Value, reveal: true), Is.EqualTo("<i>Note:</i>secret"));
    }

    // Whether markers in a row are openings can depend on a close further down, so taking them out of
    // the value has to look there too.
    [TestCase("~!__A:__ one ~!~!{Ending} two\nSecret.!~!~!~")]
    [TestCase("~!__A:__ one ~!~!{Ending} two\n__B:__ three!~!~!~")]
    public void Parse_RowWhoseNestedSpoilersCloseOnALaterLine_CarriesNoMarkers(string input)
    {
        var stat = DescriptionParser.Parse(input).Stats[0];

        Assert.That(SpoilerHtmlProcessor.Process(stat.Value, reveal: true), Is.EqualTo("one  two"));
    }

    [Test]
    public void Parse_SpoilerRowThatNeverCloses_LeavesTheProseAndItsOwnSpoilersAlone()
    {
        const string prose = "Long public biography. ~!He dies!~ The end.";

        var result = DescriptionParser.Parse($"~!__Alias:__ X\n\n{prose}");

        Assert.That(result.Stats.Single().IsRowSpoiler, Is.True);
        Assert.That(result.Prose, Is.EqualTo(prose));
    }

    [Test]
    public void Parse_SpoilerBlockThatNeverCloses_StillKeepsItsRowsAsSpoilers()
    {
        // Defensive: an unterminated block shouldn't spill the rest of the stats into prose either.
        var input = "__A:__ one\n~!__B:__ two\n__C:__ three";

        var result = DescriptionParser.Parse(input);

        Assert.That(result.Stats.Count, Is.EqualTo(3));
        Assert.That(result.Stats[0].IsRowSpoiler, Is.False);
        Assert.That(result.Stats[1].IsRowSpoiler, Is.True);
        Assert.That(result.Stats[2].IsRowSpoiler, Is.True);
    }
}

public class DescriptionTruncationHeuristicTests
{
    [Test]
    public void IsTruncated_NullOrEmpty_False()
    {
        Assert.That(DescriptionTruncationHeuristic.IsTruncated(null), Is.False);
        Assert.That(DescriptionTruncationHeuristic.IsTruncated(""), Is.False);
        Assert.That(DescriptionTruncationHeuristic.IsTruncated("   "), Is.False);
    }

    [Test]
    public void IsTruncated_ShortText_False()
    {
        Assert.That(DescriptionTruncationHeuristic.IsTruncated("Just one short sentence."), Is.False);
    }

    [Test]
    public void IsTruncated_VisibleCharOverflow_True()
    {
        // 8 lines * 40 chars = 320. Beyond that should trip the visible-char rule.
        var text = new string('a', 500);
        Assert.That(DescriptionTruncationHeuristic.IsTruncated(text), Is.True);
    }

    [Test]
    public void IsTruncated_TextThatFitsAt45CharsPerLineButNotAt40_IsTruncated()
    {
        // The bio renders at Body2 (15sp), not the 14sp the old constant assumed, so fewer
        // characters fit per line than 45. #138's rule: where the estimate has to be wrong, it
        // should show a redundant "Read more" rather than silently tail-truncate the text away.
        var text = new string('a', 340);

        Assert.That(DescriptionTruncationHeuristic.IsTruncated(text), Is.True);
    }

    [Test]
    public void IsTruncated_ManyLineBreaks_True()
        // Once the markdown processor emits <br> for character and staff bios (#138), this is the
        // branch that catches a short-but-tall bio.
        => Assert.That(DescriptionTruncationHeuristic.IsTruncated("One.<br>Two.<br>Three.<br>Four."), Is.True);

    [Test]
    public void IsTruncated_HtmlTagsDontCountTowardLimit()
    {
        // Lots of tag markup but few visible chars + no break tags = not truncated.
        var text = "<b>hi</b><i>there</i><u>!</u>";
        Assert.That(DescriptionTruncationHeuristic.IsTruncated(text), Is.False);
    }

    [Test]
    public void IsTruncated_ManyParagraphBreaks_True()
    {
        // 3+ paragraph breaks even with short total chars = visually long.
        var text = "<p>One.</p><p>Two.</p><p>Three.</p>";
        Assert.That(DescriptionTruncationHeuristic.IsTruncated(text), Is.True);
    }

    [Test]
    public void IsTruncated_EntityDecode_DoesntInflateCount()
    {
        // &amp; is 5 chars in source, 1 char visible. Make sure we count visible.
        var text = string.Concat(Enumerable.Repeat("&amp;", 100));
        // 100 visible chars after decode; well below the 360 threshold and no breaks.
        Assert.That(DescriptionTruncationHeuristic.IsTruncated(text), Is.False);
    }
}
