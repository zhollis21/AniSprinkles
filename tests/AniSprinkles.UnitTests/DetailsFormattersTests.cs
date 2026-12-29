namespace AniSprinkles.UnitTests;

// ─────────────────────────────────────────────────────────────────────────────
// SpoilerHtmlProcessor
// ─────────────────────────────────────────────────────────────────────────────

public class SpoilerHtmlProcessorTests
{
    [Test]
    public void Process_NullOrEmpty_ReturnsEmpty()
    {
        Assert.That(SpoilerHtmlProcessor.Process(null, reveal: false), Is.EqualTo(string.Empty));
        Assert.That(SpoilerHtmlProcessor.Process("", reveal: true), Is.EqualTo(string.Empty));
    }

    [Test]
    public void Process_NoSpoilers_ReturnsInputUnchanged()
    {
        var html = "<p>Just a regular description.</p>";
        Assert.That(SpoilerHtmlProcessor.Process(html, reveal: false), Is.EqualTo(html));
        Assert.That(SpoilerHtmlProcessor.Process(html, reveal: true), Is.EqualTo(html));
    }

    [Test]
    public void Process_Reveal_StripsMarkers()
    {
        var input = "Setup. ~!The villain is the butler.!~ End.";
        var revealed = SpoilerHtmlProcessor.Process(input, reveal: true);

        Assert.That(revealed, Does.Contain("The villain is the butler."));
        Assert.That(revealed, Does.Not.Contain("~!"));
        Assert.That(revealed, Does.Not.Contain("!~"));
    }

    [Test]
    public void Process_Hide_RedactsSpoilerContent()
    {
        var input = "Setup. ~!The villain is the butler.!~ End.";
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);

        Assert.That(hidden, Does.Not.Contain("villain"));
        Assert.That(hidden, Does.Not.Contain("butler"));
        Assert.That(hidden, Does.Not.Contain("~!"));
        Assert.That(hidden, Does.Contain("Setup."));
        Assert.That(hidden, Does.Contain("End."));
    }

    [Test]
    public void Process_MultipleSpoilers_HandledIndependently()
    {
        var input = "A ~!secret one!~ middle ~!secret two!~ end";
        var revealed = SpoilerHtmlProcessor.Process(input, reveal: true);

        Assert.That(revealed, Does.Contain("secret one"));
        Assert.That(revealed, Does.Contain("secret two"));
        Assert.That(revealed, Does.Contain("middle"));
        Assert.That(revealed, Does.Not.Contain("~!"));
    }

    [Test]
    public void Process_SpoilerSpansNewlines_HiddenCorrectly()
    {
        var input = "Start ~!line one\nline two!~ end";
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);

        Assert.That(hidden, Does.Not.Contain("line one"));
        Assert.That(hidden, Does.Not.Contain("line two"));
    }

    // ---- Labels (#237) ------------------------------------------------------------------------------

    [TestCase("x ~!{Ending Spoiler} Bobby dies!~ y", "[Ending Spoiler]")]
    [TestCase("x ~!{  Ending  } Bobby dies!~ y", "[Ending]")]
    [TestCase("x ~!{Ending}\nBobby dies\n!~ y", "[Ending]")]
    [TestCase("x ~!{__Big__ *twist*} Bobby dies!~ y", "[__Big__ *twist*]")]
    [TestCase("x ~!{A & B} Bobby dies!~ y", "[A &amp; B]")]
    [TestCase("x ~!{A &amp; B} Bobby dies!~ y", "[A &amp; B]")]
    [TestCase("x ~!{} Bobby dies!~ y", "[spoiler]")]
    [TestCase("x ~!{  } Bobby dies!~ y", "[spoiler]")]
    public void Process_LabelledSpoiler_ShowsTheLabelOnlyWhileHidden(string input, string chip)
    {
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);
        var revealed = SpoilerHtmlProcessor.Process(input, reveal: true);

        Assert.That(hidden, Does.Contain(chip));
        Assert.That(hidden, Does.Not.Contain("Bobby"));
        Assert.That(revealed, Does.Contain("Bobby dies"));
        Assert.That(revealed, Does.Not.Contain("{"));
        Assert.That(revealed, Does.Not.Contain("}"));
    }

    // AniList: labels may not contain curly braces, angle brackets or line breaks, and the label
    // follows the marker directly. Anything else is the spoiler's own text.
    [TestCase("~!{a<b} Bobby!~")]
    [TestCase("~!{a\nb} Bobby!~")]
    [TestCase("~!{a{b} Bobby!~")]
    [TestCase("~!{never closed Bobby!~")]
    [TestCase("~! {spaced} Bobby!~")]
    public void Process_BracesThatAreNotALabel_StayPartOfTheSpoiler(string input)
    {
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: false), Does.Contain("[spoiler]"));
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: false), Does.Not.Contain("Bobby"));
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: true), Does.Contain("{"));
    }

    // ---- Nesting (#237) -----------------------------------------------------------------------------

    [TestCase("a ~!one ~!two!~ three!~ b")]
    [TestCase("a ~!one ~!two ~!three!~ two!~ one!~ b")]
    [TestCase("a ~!~!one!~ two ~!three!~!~ b")]
    [TestCase("a ~!{L} one ~!{M} two!~ three!~ b")]
    public void Process_NestedSpoiler_HidesUpToTheOuterClose(string input)
    {
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);
        var revealed = SpoilerHtmlProcessor.Process(input, reveal: true);

        Assert.That(hidden, Does.StartWith("a <span"));
        Assert.That(hidden, Does.EndWith("</span> b"));
        Assert.That(hidden, Does.Not.Contain("one").And.Not.Contain("two").And.Not.Contain("three"));
        Assert.That(revealed, Does.Contain("one").And.Contain("two").And.Contain("three"));
        Assert.That(revealed, Does.Not.Contain("~!").And.Not.Contain("!~").And.Not.Contain("{"));
    }

    [Test]
    public void Process_OuterSpoilerThatNeverCloses_HidesToTheLastClose()
    {
        // Which marker was forgotten is unknowable, so hide everything it could have meant.
        var hidden = SpoilerHtmlProcessor.Process("a ~!one ~!two!~ three ~!four!~ b", reveal: false);

        Assert.That(hidden, Does.StartWith("a <span"));
        Assert.That(hidden, Does.EndWith("</span> b"));
        Assert.That(hidden, Does.Not.Contain("one").And.Not.Contain("three").And.Not.Contain("four"));
    }

    [TestCase("a ~!one b")]
    [TestCase("a one!~ b")]
    [TestCase("!~ a ~!")]
    public void Process_MarkerWithNoPartner_IsLeftAlone(string input)
    {
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: false), Is.EqualTo(input));
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: true), Is.EqualTo(input));
        Assert.That(SpoilerHtmlProcessor.ContainsSpoilers(input), Is.False);
    }

    // "~!~" holds both markers at once. Inside a spoiler it is text ending in a tilde and then the close.
    [TestCase("x ~!He says bye~!~ y", "x He says bye~ y")]
    [TestCase("x ~!~~Bobby~~ dies ~~twice~~!~ y", "x <s>Bobby</s> dies <s>twice</s> y")]
    [TestCase("x ~!bye~!~~!Bobby!~ y", "x bye~Bobby y")]
    [TestCase("x ~!one ~!~~Bobby~~!~ twice!~ y", "x one <s>Bobby</s> twice y")]
    public void Process_TildeNextToAMarker_IsNotMistakenForAnother(string input, string expectedRevealed)
    {
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);

        Assert.That(hidden, Does.StartWith("x <span").And.EndWith("</span> y"));
        Assert.That(hidden, Does.Not.Contain("bye").And.Not.Contain("Bobby").And.Not.Contain("twice"));
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: true), Is.EqualTo(expectedRevealed));
        Assert.That(SpoilerHtmlProcessor.ContainsSpoilers(input), Is.True);
    }

    // A tilde that starts a word, after a space or another marker, opens a spoiler inside this one.
    [TestCase("x ~!one ~!~two!~ three!~ y", "x one ~two three y")]
    [TestCase("x ~!one ~!~two~!~ three!~ y", "x one ~two~ three y")]
    [TestCase("x ~!~!~two!~ three!~ y", "x ~two three y")]
    [TestCase("x ~!{Ending}~!~two!~ three!~ y", "x ~two three y")]
    [TestCase("x ~!one ~!~!~two!~ three!~ four!~ y", "x one ~two three four y")]
    [TestCase("x ~!one ~!two!~~!~three!~ four!~ y", "x one two~three four y")]
    [TestCase("x ~!one\n~!~two!~ three!~ y", "~two three y")]
    public void Process_NestedSpoilerStartingWithATilde_IsHiddenWhole(string input, string expectedRevealed)
    {
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);

        Assert.That(hidden, Does.Not.Contain("two").And.Not.Contain("three").And.EndWith(" y"));
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: true), Does.EndWith(expectedRevealed));
    }

    // The tilde ends the text when a space follows it, even if one also comes before it.
    [Test]
    public void Process_SpoilerEndingInASeparateTilde_DoesNotHideTheTextAfterIt()
    {
        var hidden = SpoilerHtmlProcessor.Process("x ~!bye ~!~ public ~!other!~ y", reveal: false);

        Assert.That(hidden, Does.Contain(" public ").And.Not.Contain("bye").And.Not.Contain("other"));
    }

    // The same characters are openings in a row before text, and closings in a row after a tilde.
    [TestCase("a ~!~!secret!~!~ b ~!other!~ c", "secret b other")]
    [TestCase("a ~!~!~!secret!~!~!~ b ~!other!~ c", "secret b other")]
    [TestCase("a ~!one ~!~!secret!~!~!~ b ~!other!~ c", "one secret b other")]
    [TestCase("a ~!one ~!~!secret~!~!~!~ b ~!other!~ c", "one secret~ b other")]
    public void Process_MarkersInARow_PairUp(string input, string revealed)
    {
        const string chip = "<span style=\"color:#FF6B9D\">[spoiler]</span>";

        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: false), Is.EqualTo($"a {chip} b {chip} c"));
        Assert.That(SpoilerHtmlProcessor.Process(input, reveal: true), Is.EqualTo($"a {revealed} c"));
    }

    [TestCase("x ~!bye~!~~~public~~ y", " <s>public</s> y")]
    [TestCase("x ~!bye~!~! y", "! y")]
    [TestCase("x ~!bye~!~~ y", "~ y")]
    public void Process_TildesAfterATildeEndingSpoiler_DoNotStopItClosing(string input, string visibleAfter)
    {
        var hidden = SpoilerHtmlProcessor.Process(input, reveal: false);

        Assert.That(hidden, Does.Contain("[spoiler]").And.Not.Contain("bye"));
        Assert.That(hidden, Does.EndWith(visibleAfter.TrimStart()));
    }

    [Test]
    public void Process_CloseInsideWhatLooksLikeALabel_StillClosesTheSpoiler()
        => Assert.That(
            SpoilerHtmlProcessor.Process("x ~!{Bobby!~ y}", reveal: false),
            Does.Contain("[spoiler]").And.Not.Contain("Bobby").And.EndWith(" y}"));

    // ---- Spoilers next to Markdown (#237) ------------------------------------------------------------

    [TestCase("_Note:_~!secret!~", "<i>Note:</i>secret")]
    [TestCase("~!one!~~!two!~~!three!~", "onetwothree")]
    public void Process_Reveal_DoesNotLetTheTextAroundAMarkerJoinIntoMarkdown(string input, string expected)
        => Assert.That(SpoilerHtmlProcessor.Process(input, reveal: true), Is.EqualTo(expected));

    [Test]
    public void Process_PlaceholderCharactersInTheBio_CannotStandInForASpoiler()
    {
        // Spoilers are held as an index between two private-use characters. A bio carrying its own
        // would otherwise name a spoiler that doesn't exist.
        var hidden = SpoilerHtmlProcessor.Process("a \uE0007\uE001 ~!secret!~", reveal: false);

        Assert.That(hidden, Does.StartWith("a 7 <span"));
        Assert.That(hidden, Does.Not.Contain("secret"));
    }

    [Test]
    public void ContainsSpoilers_DetectsPresence()
    {
        Assert.That(SpoilerHtmlProcessor.ContainsSpoilers(null), Is.False);
        Assert.That(SpoilerHtmlProcessor.ContainsSpoilers(""), Is.False);
        Assert.That(SpoilerHtmlProcessor.ContainsSpoilers("plain text"), Is.False);
        Assert.That(SpoilerHtmlProcessor.ContainsSpoilers("text ~!hidden!~ more"), Is.True);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// FuzzyDateFormatter
// ─────────────────────────────────────────────────────────────────────────────

public class FuzzyDateFormatterTests
{
    [Test]
    public void Format_Null_ReturnsNull()
    {
        Assert.That(FuzzyDateFormatter.Format(null), Is.Null);
    }

    [Test]
    public void Format_FullDate_RendersFullForm()
    {
        var result = FuzzyDateFormatter.Format(new MediaDate { Year = 1989, Month = 7, Day = 15 });
        Assert.That(result, Is.EqualTo("Jul 15, 1989"));
    }

    [Test]
    public void Format_FullDate_NoYear_RendersMonthDay()
    {
        var result = FuzzyDateFormatter.Format(new MediaDate { Year = 1989, Month = 7, Day = 15 }, includeYear: false);
        Assert.That(result, Is.EqualTo("Jul 15"));
    }

    [Test]
    public void Format_MonthAndDayOnly_RendersMonthDay()
    {
        var result = FuzzyDateFormatter.Format(new MediaDate { Month = 3, Day = 15 });
        Assert.That(result, Is.EqualTo("Mar 15"));
    }

    [Test]
    public void Format_YearAndMonthOnly_RendersMonthYear()
    {
        var result = FuzzyDateFormatter.Format(new MediaDate { Year = 2003, Month = 11 });
        Assert.That(result, Is.EqualTo("Nov 2003"));
    }

    [Test]
    public void Format_YearOnly_RendersYear()
    {
        var result = FuzzyDateFormatter.Format(new MediaDate { Year = 2003 });
        Assert.That(result, Is.EqualTo("2003"));
    }

    [Test]
    public void Format_AllNull_ReturnsNull()
    {
        Assert.That(FuzzyDateFormatter.Format(new MediaDate()), Is.Null);
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(13)]
    public void Format_OutOfRangeMonth_IgnoresMonth(int month)
    {
        var result = FuzzyDateFormatter.Format(new MediaDate { Year = 1990, Month = month });
        Assert.That(result, Is.EqualTo("1990"));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// YearsActiveFormatter
// ─────────────────────────────────────────────────────────────────────────────

public class YearsActiveFormatterTests
{
    [Test]
    public void Format_NullEverything_ReturnsNull()
    {
        Assert.That(YearsActiveFormatter.Format(null, null), Is.Null);
    }

    [Test]
    public void Format_EmptyEverything_ReturnsNull()
    {
        Assert.That(YearsActiveFormatter.Format([], null), Is.Null);
    }

    [Test]
    public void Format_SingleYear_ActivePresent()
    {
        Assert.That(YearsActiveFormatter.Format([1986], null), Is.EqualTo("1986–present"));
    }

    [Test]
    public void Format_TwoYears_ClosedRange()
    {
        Assert.That(YearsActiveFormatter.Format([1986, 2019], null), Is.EqualTo("1986–2019"));
    }

    [Test]
    public void Format_StartYear_PlusDateOfDeath_ClosedRange()
    {
        var dod = new MediaDate { Year = 2019 };
        Assert.That(YearsActiveFormatter.Format([1986], dod), Is.EqualTo("1986–2019"));
    }

    [Test]
    public void Format_NoYearsActive_DateOfDeathOnly_RendersDeceased()
    {
        var dod = new MediaDate { Year = 2019 };
        Assert.That(YearsActiveFormatter.Format([], dod), Is.EqualTo("(deceased 2019)"));
    }

    [Test]
    public void Format_TwoYears_OverridesDateOfDeath()
    {
        // Trust yearsActive[1] over dateOfDeath when both set; AniList sometimes has a retirement
        // year before death year and we want the active range, not the lifespan.
        var dod = new MediaDate { Year = 2019 };
        Assert.That(YearsActiveFormatter.Format([1986, 2010], dod), Is.EqualTo("1986–2010"));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// BirthdayChecker
// ─────────────────────────────────────────────────────────────────────────────

public class BirthdayCheckerTests
{
    [Test]
    public void IsBirthdayToday_Null_False()
    {
        Assert.That(BirthdayChecker.IsBirthdayToday(null, new DateTime(2026, 4, 30)), Is.False);
    }

    [Test]
    public void IsBirthdayToday_NoMonthOrDay_False()
    {
        Assert.That(BirthdayChecker.IsBirthdayToday(new MediaDate { Year = 1990 }, new DateTime(2026, 4, 30)), Is.False);
    }

    [Test]
    public void IsBirthdayToday_MatchingMonthDay_True()
    {
        var dob = new MediaDate { Year = 1989, Month = 4, Day = 30 };
        Assert.That(BirthdayChecker.IsBirthdayToday(dob, new DateTime(2026, 4, 30)), Is.True);
    }

    [Test]
    public void IsBirthdayToday_MatchingMonthDay_NoYear_True()
    {
        var dob = new MediaDate { Month = 4, Day = 30 };
        Assert.That(BirthdayChecker.IsBirthdayToday(dob, new DateTime(2026, 4, 30)), Is.True);
    }

    [Test]
    public void IsBirthdayToday_DifferentDay_False()
    {
        var dob = new MediaDate { Month = 4, Day = 29 };
        Assert.That(BirthdayChecker.IsBirthdayToday(dob, new DateTime(2026, 4, 30)), Is.False);
    }

    [Test]
    public void IsBirthdayToday_Feb29_LeapYear_MatchesFeb29()
    {
        var dob = new MediaDate { Month = 2, Day = 29 };
        Assert.That(BirthdayChecker.IsBirthdayToday(dob, new DateTime(2024, 2, 29)), Is.True);
    }

    [Test]
    public void IsBirthdayToday_Feb29_NonLeapYear_FallsBackToFeb28()
    {
        var dob = new MediaDate { Month = 2, Day = 29 };
        Assert.That(BirthdayChecker.IsBirthdayToday(dob, new DateTime(2026, 2, 28)), Is.True);
        Assert.That(BirthdayChecker.IsBirthdayToday(dob, new DateTime(2026, 3, 1)), Is.False);
    }
}
