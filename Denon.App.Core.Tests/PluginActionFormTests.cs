using Denon.App.Desktop.ViewModels;
using Denon.App.PluginSdk;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>The Plugins page form for actions that take input (#78), built from <see cref="PluginActionDescriptor.Parameters"/>.</summary>
public sealed class PluginActionFormTests
{
    private static PluginActionDescriptor Action(params PluginActionParameter[] parameters) =>
        new("set_volume", "Set volume", "Sets the volume of a Cast device.") { Parameters = parameters };

    [Fact]
    public void Each_parameter_gets_a_field_of_its_type()
    {
        var form = new PluginActionForm(Action(
            new("level", "integer", "Volume 0-100.", Required: true),
            new("gain", "number", "Gain."),
            new("includeImage", "boolean", "Return the artwork."),
            new("device", "string", "Device name or id."),
            new(" ", "string", "No name: left out.")));

        Assert.Equal(["level", "gain", "includeImage", "device"], form.Fields.Select(static f => f.Name));
        Assert.Equal(
            [PluginActionFieldKind.Integer, PluginActionFieldKind.Number, PluginActionFieldKind.Boolean, PluginActionFieldKind.Text],
            form.Fields.Select(static f => f.Kind));
        Assert.Equal("level *", form.Fields[0].Label);
        Assert.Equal("Set volume", form.Title);
        Assert.True(form.Fields[2].IsBoolean);
        Assert.False(form.Fields[2].IsTextEntry);
        Assert.Equal([PluginActionField.Unset, PluginActionField.True, PluginActionField.False], form.Fields[2].Choices.Select(static c => c.Value));
    }

    [Fact]
    public void A_missing_required_value_or_a_bad_number_stops_the_run()
    {
        var form = new PluginActionForm(Action(
            new("level", "integer", "Volume.", Required: true),
            new("gain", "number", "Gain.")));
        form.Fields[1].Value = "abc";

        Assert.False(form.TryBuild(out _));
        Assert.Equal("level is needed. gain must be a number.", form.Error);
        Assert.True(form.HasError);
        Assert.True(form.Fields[0].HasError);
        Assert.True(form.Fields[1].HasError);

        form.Fields[0].Value = "4.5";
        Assert.False(form.TryBuild(out _));
        Assert.Contains("level must be a whole number.", form.Error);

        form.Fields[0].Value = " 42 ";
        form.Fields[1].Value = "0.75";
        Assert.True(form.TryBuild(out var parameters));
        Assert.False(form.HasError);
        Assert.Equal("42", parameters["level"]);
        Assert.Equal("0.75", parameters["gain"]);
    }

    [Fact]
    public void Empty_optional_values_are_not_sent_and_text_is_trimmed()
    {
        var form = new PluginActionForm(Action(
            new("device", "string", "Device."),
            new("includeImage", "boolean", "Image."),
            new("name", "string", "Name.")));
        form.Fields[2].Value = "  Living room  ";

        Assert.True(form.TryBuild(out var parameters));
        Assert.Equal(["name"], parameters.Keys);
        Assert.Equal("Living room", parameters["name"]);

        form.Fields[1].Value = PluginActionField.False;
        Assert.True(form.TryBuild(out parameters));
        Assert.Equal("false", parameters["includeImage"]);
    }

    [Fact]
    public void A_required_yes_no_field_starts_at_no_and_has_no_empty_choice()
    {
        var field = new PluginActionForm(Action(new PluginActionParameter("on", "boolean", "Power.", Required: true))).Fields[0];

        Assert.Equal(PluginActionField.False, field.Value);
        Assert.DoesNotContain(field.Choices, static c => c.Value == PluginActionField.Unset);
        Assert.Null(field.Validate(out var value));
        Assert.Equal("false", value);
    }

    [Fact]
    public void An_unknown_type_is_a_text_field()
    {
        var field = new PluginActionForm(Action(new PluginActionParameter("color", "hex", "A color."))).Fields[0];

        Assert.Equal(PluginActionFieldKind.Text, field.Kind);
        Assert.Equal("text", field.Hint);
    }
}
