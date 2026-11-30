using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>Finding the home's latitude and longitude from a town's name (the sun trigger's location).</summary>
public sealed class PlaceSearchTests
{
    private const string Copenhagens = """
        {"results":[
          {"name":"Copenhagen","latitude":55.67594,"longitude":12.56553,"country_code":"DK","country":"Denmark","admin1":"Capital Region"},
          {"name":"Copenhagen","latitude":43.89396,"longitude":-75.67381,"country_code":"US","country":"United States","admin1":"New York"},
          {"name":"Broken","latitude":123.0,"longitude":12.0,"country":"Nowhere"},
          {"name":"No numbers","country":"Denmark"}
        ]}
        """;

    [Theory]
    [InlineData("Copenhagen, Denmark", "Copenhagen", "Denmark")]
    [InlineData("  Copenhagen  ", "Copenhagen", null)]
    [InlineData("Copenhagen,", "Copenhagen", null)]
    [InlineData("Springfield, Illinois, US", "Springfield", "Illinois, US")]
    [InlineData("", "", null)]
    [InlineData(null, "", null)]
    public void The_name_is_searched_and_the_rest_narrows_it(string? query, string name, string? within)
    {
        Assert.Equal((name, within), PlaceSearchService.SplitQuery(query));
    }

    [Fact]
    public void A_very_long_name_is_cut()
    {
        Assert.Equal(PlaceSearchService.MaxQueryLength, PlaceSearchService.SplitQuery(new string('a', 500)).Name.Length);
    }

    [Fact]
    public void Places_without_valid_numbers_are_left_out()
    {
        var places = PlaceSearchService.ParseResults(Copenhagens, null);

        Assert.Equal(2, places.Count);
        Assert.Equal("Copenhagen, Capital Region, Denmark", places[0].Label);
        Assert.Equal(55.67594, places[0].Latitude);
        Assert.Equal(12.56553, places[0].Longitude);
    }

    [Theory]
    [InlineData("Denmark", "Denmark")]
    [InlineData("denmark", "Denmark")]
    [InlineData("DK", "Denmark")]
    [InlineData("New York", "United States")]
    [InlineData("York", "United States")] // a whole word of the region
    [InlineData("Capital", "Denmark")]
    [InlineData("USA", null)] // matches neither: both stay, so a misspelled country does not hide the city
    public void The_country_or_region_narrows_the_places(string within, string? onlyCountry)
    {
        var places = PlaceSearchService.ParseResults(Copenhagens, within);

        if (onlyCountry is null)
        {
            Assert.Equal(2, places.Count);
        }
        else
        {
            Assert.Equal(onlyCountry, Assert.Single(places).Country);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"generationtime_ms":0.1}""")]
    [InlineData("""{"results":null}""")]
    [InlineData("not json")]
    public void No_answer_is_no_places(string json)
    {
        Assert.Empty(PlaceSearchService.ParseResults(json, null));
    }

    [Theory]
    [InlineData("Illinois, US", "Illinois")]
    [InlineData("Illinois, USA", "Illinois")] // the misspelled part matches nothing; Illinois still decides
    [InlineData("Missouri, US", "Missouri")]
    [InlineData("US", null)] // both are in the US: both stay
    public void Each_qualifier_is_matched_on_its_own(string within, string? onlyRegion)
    {
        const string springfields = """
            {"results":[
              {"name":"Springfield","latitude":37.21533,"longitude":-93.29824,"country_code":"US","country":"United States","admin1":"Missouri"},
              {"name":"Springfield","latitude":39.80172,"longitude":-89.64371,"country_code":"US","country":"United States","admin1":"Illinois"},
              {"name":"Springfield","latitude":-27.65,"longitude":152.92,"country_code":"AU","country":"Australia","admin1":"Queensland"}
            ]}
            """;

        var places = PlaceSearchService.ParseResults(springfields, within);

        if (onlyRegion is null)
        {
            Assert.Equal(2, places.Count);
            Assert.All(places, p => Assert.Equal("United States", p.Country));
        }
        else
        {
            Assert.Equal(onlyRegion, Assert.Single(places).Region);
        }
    }

    [Fact]
    public void At_most_five_places_come_back()
    {
        var many = "{\"results\":[" + string.Join(",", Enumerable.Range(0, 9).Select(i =>
            $"{{\"name\":\"Town {i}\",\"latitude\":{i},\"longitude\":{i}}}")) + "]}";

        Assert.Equal(5, PlaceSearchService.ParseResults(many, null).Count);
    }

    [Fact]
    public void The_label_names_each_part_once()
    {
        Assert.Equal("Paris, France", new PlaceMatch("Paris", "Paris", "France", 48.85, 2.35).Label);
        Assert.Equal("Monaco", new PlaceMatch("Monaco", null, "", 43.73, 7.42).Label);
    }
}
