using Denon.App.Core.Models;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The receiver's own input names (SSFUN) and hidden inputs (SSSOD), and the input lists built from them. The names
/// here are made-up test data: any receiver can have any names.
/// </summary>
public sealed class ReceiverInputNamesTests
{
    private static readonly string[] SampleAnswer =
    [
        "SSFUNSAT/CBL Cable Box",
        "SSFUNDVD DVD",
        "SSFUNBD Blu-ray",
        "SSFUNGAME Game",
        "SSFUNMPLAY Apple TV",
        "SSFUNTV TV Audio",
        "SSFUNAUX1 Front AUX",
        "SSFUNCD CD",
        "SSFUNPHONO Phono",
        "SSFUN END",
        "SSSODSAT/CBL USE",
        "SSSODDVD DEL",
        "SSSODBD USE",
        "SSSODGAME USE",
        "SSSODMPLAY USE",
        "SSSODTV USE",
        "SSSODAUX1 USE",
        "SSSODCD DEL",
        "SSSODPHONO DEL",
        "SSSOD END",
    ];

    private static ReceiverInputCatalog Sample() => new(ReceiverInputNames.Parse(SampleAnswer));

    // ---- The lines ---------------------------------------------------------------------------------------------

    [Fact]
    public void SSFUN_lines_give_each_code_its_name_in_the_receivers_order()
    {
        var names = ReceiverInputNames.Parse(SampleAnswer);

        Assert.Equal("Cable Box", names.NameFor("SAT/CBL"));
        Assert.Equal("Apple TV", names.NameFor("mplay"));
        Assert.Equal("Front AUX", names.NameFor("AUX1"));
        Assert.Null(names.NameFor("BT")); // not in the answer
        Assert.Equal(["SAT/CBL", "DVD", "BD", "GAME", "MPLAY", "TV", "AUX1", "CD", "PHONO"], names.Names.Select(static p => p.Key));
    }

    [Fact]
    public void SSSOD_lines_say_which_inputs_are_hidden()
    {
        var names = ReceiverInputNames.Parse(SampleAnswer);

        Assert.True(names.IsDeleted("DVD"));
        Assert.True(names.IsDeleted("cd"));
        Assert.True(names.IsDeleted("PHONO"));
        Assert.False(names.IsDeleted("TV"));
        Assert.False(names.IsDeleted("BT")); // not in the answer: not hidden
    }

    [Theory]
    [InlineData("SSFUN END")]
    [InlineData("SSFUNTV")]            // no name
    [InlineData("SSFUNTV    ")]        // only spaces
    [InlineData("SSFUN Name")]         // no code
    [InlineData("SSFUN50 Fifty")]      // a number is no input code
    [InlineData("SSFUNTV\u0007X")]     // no space after the code
    [InlineData("SSSODTV MAYBE")]
    [InlineData("SSSOD END")]
    [InlineData("SSINFAISFSV 48K")]    // another SS line
    [InlineData("MVMAX 98")]
    public void Other_lines_change_nothing(string line) =>
        Assert.False(ReceiverInputNames.Empty.Apply(line).HasAny);

    [Fact]
    public void A_name_keeps_its_spaces_and_loses_the_padding()
    {
        var names = ReceiverInputNames.Empty.Apply("  SSFUNMPLAY  My Media Box   \r");
        Assert.Equal("My Media Box", names.NameFor("MPLAY"));
    }

    [Fact]
    public void A_later_line_for_the_same_code_wins()
    {
        var names = ReceiverInputNames.Parse(["SSFUNTV TV Audio", "SSFUNTV Television", "SSSODTV DEL", "SSSODTV USE"]);

        Assert.Equal("Television", names.NameFor("TV"));
        Assert.Single(names.Names);
        Assert.False(names.IsDeleted("TV"));
    }

    [Fact]
    public void A_merge_takes_the_newer_state_of_each_input_and_keeps_the_rest()
    {
        var first = ReceiverInputNames.Parse(SampleAnswer);
        var newer = ReceiverInputNames.Parse(["SSFUNMPLAY Shield", "SSSODCD USE", "SSSODTV DEL"]);

        var merged = first.Merge(newer);

        Assert.Equal("Shield", merged.NameFor("MPLAY"));
        Assert.Equal("Cable Box", merged.NameFor("SAT/CBL")); // the newer read did not say
        Assert.False(merged.IsDeleted("CD"));                  // shown again
        Assert.True(merged.IsDeleted("TV"));
        Assert.True(merged.IsDeleted("DVD"));                  // still hidden
        Assert.Equal(first.Names.Select(static p => p.Key), merged.Names.Select(static p => p.Key)); // order kept
    }

    [Fact]
    public void The_same_lines_give_an_equal_value()
    {
        Assert.Equal(ReceiverInputNames.Parse(SampleAnswer), ReceiverInputNames.Parse(SampleAnswer));
        Assert.NotEqual(ReceiverInputNames.Parse(SampleAnswer), ReceiverInputNames.Parse(SampleAnswer).Apply("SSFUNTV Telly"));
        Assert.Equal(ReceiverInputNames.Empty, ReceiverInputNames.Parse([]));
    }

    // ---- The lists ---------------------------------------------------------------------------------------------

    [Fact]
    public void Without_the_receivers_names_the_lists_are_the_fixed_table()
    {
        var catalog = ReceiverInputCatalog.Default;

        Assert.Equal(DenonCatalog.FixedInputSources, catalog.InputSources);
        Assert.Equal("SOURCE", catalog.Zone2Sources[0].Code);
        Assert.Equal(DenonCatalog.FixedInputSources, catalog.Zone2Sources.Skip(1));
        Assert.Equal("TV Audio", catalog.GetFriendlyInputName("TV"));
        Assert.Equal("Media Player", catalog.GetFriendlyInputName("MPLAY"));
    }

    [Fact]
    public void The_receivers_names_replace_the_labels_and_the_codes_stay()
    {
        var catalog = Sample();

        var mplay = Assert.Single(catalog.InputSources, static o => o.Code == "MPLAY");
        Assert.Equal("Apple TV", mplay.DisplayName);
        Assert.Equal("MPLAY", mplay.ShortLabel);
        Assert.Equal("Cable Box", catalog.InputSources.Single(static o => o.Code == "SAT/CBL").DisplayName);
        Assert.Equal("Apple TV", catalog.GetFriendlyInputName("mplay"));
        Assert.Equal("Apple TV", catalog.GetFriendlyZone2SourceName("MPLAY"));
        Assert.Equal("Main zone source", catalog.GetFriendlyZone2SourceName("SOURCE"));
    }

    [Fact]
    public void Hidden_inputs_leave_the_lists_but_keep_their_name()
    {
        var catalog = Sample();

        Assert.DoesNotContain(catalog.InputSources, static o => o.Code is "CD" or "PHONO" or "DVD");
        Assert.DoesNotContain(catalog.Zone2Sources, static o => o.Code is "CD" or "PHONO" or "DVD");
        // The receiver can still be on a hidden input (chosen before it was hidden): the label still reads well.
        Assert.Equal("CD", catalog.GetFriendlyInputName("CD"));
    }

    [Fact]
    public void Inputs_the_receiver_does_not_name_keep_the_fixed_name()
    {
        var catalog = Sample();

        Assert.Equal("Bluetooth", catalog.InputSources.Single(static o => o.Code == "BT").DisplayName);
        Assert.Equal("HEOS Music", catalog.GetFriendlyInputName("NET"));
        Assert.Equal("FM / AM", catalog.GetFriendlyInputName("TUNER"));
    }

    [Fact]
    public void An_input_only_the_receiver_names_comes_after_the_fixed_ones()
    {
        var catalog = new ReceiverInputCatalog(ReceiverInputNames.Parse(["SSFUNAUX2 Turntable", "SSFUNTV Telly", "SSFUNXYZ Odd One"]));

        var codes = catalog.InputSources.Select(static o => o.Code).ToList();
        Assert.Equal(DenonCatalog.FixedInputSources.Select(static o => o.Code), codes.Take(DenonCatalog.FixedInputSources.Count));
        Assert.Equal(["AUX2", "XYZ"], codes.Skip(DenonCatalog.FixedInputSources.Count));
        Assert.Equal("Turntable", catalog.GetFriendlyInputName("AUX2"));

        // Zone 2 takes only codes it knows: "Z2" with a made-up code is not sent.
        Assert.Contains(catalog.Zone2Sources, static o => o.Code == "AUX2");
        Assert.DoesNotContain(catalog.Zone2Sources, static o => o.Code == "XYZ");
    }

    [Fact]
    public void An_X2400H_with_default_names_keeps_its_inputs_and_adds_the_ones_the_fixed_table_lacks()
    {
        // The shape of a real AVR-X2400H answer (2026-11-29, nothing renamed or hidden): SSFUN lists only the inputs
        // that can be renamed (no NET, TUNER, BT, PHONO); SSSOD lists the ones that can be hidden (no BT, PHONO).
        var catalog = new ReceiverInputCatalog(ReceiverInputNames.Parse(
        [
            "SSFUNDVD DVD", "SSFUNBD Blu-ray", "SSFUNTV TV Audio", "SSFUNSAT/CBL CBL/SAT", "SSFUNMPLAY Media Player",
            "SSFUNGAME Game", "SSFUNAUX1 AUX1", "SSFUNCD CD", "SSFUNAUX2 AUX2", "SSFUN END",
            "SSSODDVD USE", "SSSODBD USE", "SSSODTV USE", "SSSODSAT/CBL USE", "SSSODMPLAY USE", "SSSODGAME USE",
            "SSSODAUX1 USE", "SSSODCD USE", "SSSODAUX2 USE", "SSSODTUNER USE", "SSSODNET USE", "SSSOD END",
        ]));

        // An input in neither answer cannot be renamed or hidden: it stays, with its fixed name.
        Assert.Equal(
            [.. DenonCatalog.FixedInputSources.Select(static o => o.Code), "DVD", "AUX2"],
            catalog.InputSources.Select(static o => o.Code));
        Assert.Equal("CBL/SAT", catalog.GetFriendlyInputName("SAT/CBL")); // the receiver's spelling
        Assert.Equal("AUX1", catalog.GetFriendlyInputName("AUX1"));
        Assert.Equal("Bluetooth", catalog.GetFriendlyInputName("BT"));
        Assert.Equal("HEOS Music", catalog.GetFriendlyInputName("NET"));
        Assert.Contains(catalog.Zone2Sources, static o => o.Code == "DVD");
    }

    [Fact]
    public void The_HEOS_aliases_use_the_receivers_name_for_NET()
    {
        var catalog = new ReceiverInputCatalog(ReceiverInputNames.Parse(["SSFUNNET Streaming"]));

        Assert.Equal("Streaming", catalog.GetFriendlyInputName("NET"));
        Assert.Equal("Streaming", catalog.GetFriendlyInputName("IRADIO"));
        Assert.Equal("Streaming", catalog.GetFriendlyInputName("heos"));
        Assert.Equal("Unknown", catalog.GetFriendlyInputName("  "));
        Assert.Equal("SPOTIFY", catalog.GetFriendlyInputName("SPOTIFY"));
    }
}

/// <summary>
/// The app-wide input names (<see cref="DenonCatalog.Inputs"/>). Not run in parallel: other tests read the fixed names.
/// </summary>
[Collection(AppWideInputNamesCollection.Name)]
public sealed class AppWideInputNamesTests
{
    [Fact]
    public void The_receivers_names_go_app_wide_and_empty_goes_back_to_the_fixed_table()
    {
        var raised = 0;
        void OnChanged() => raised++;
        DenonCatalog.InputsChanged += OnChanged;
        try
        {
            var names = ReceiverInputNames.Parse(["SSFUNMPLAY Apple TV", "SSSODCD DEL"]);

            Assert.True(DenonCatalog.UseReceiverInputNames(names));
            Assert.False(DenonCatalog.UseReceiverInputNames(ReceiverInputNames.Parse(["SSFUNMPLAY Apple TV", "SSSODCD DEL"])));
            Assert.Equal(1, raised);
            Assert.Equal("Apple TV", DenonCatalog.GetFriendlyInputName("MPLAY"));
            Assert.Equal("Apple TV", DenonCatalog.InputSources.Single(static o => o.Code == "MPLAY").DisplayName);
            Assert.DoesNotContain(DenonCatalog.InputSources, static o => o.Code == "CD");
            Assert.DoesNotContain(DenonCatalog.Zone2Sources, static o => o.Code == "CD");
            Assert.True(DenonCatalog.IsZone2SourceCode("CD")); // a Z2CD line is still Zone 2's source
        }
        finally
        {
            DenonCatalog.UseReceiverInputNames(ReceiverInputNames.Empty);
            DenonCatalog.InputsChanged -= OnChanged;
        }

        Assert.Equal(2, raised);
        Assert.Same(ReceiverInputCatalog.Default, DenonCatalog.Inputs);
        Assert.Equal("Media Player", DenonCatalog.GetFriendlyInputName("MPLAY"));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppWideInputNamesCollection
{
    public const string Name = "App-wide input names";
}
