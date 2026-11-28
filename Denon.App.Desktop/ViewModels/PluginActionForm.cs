using System.Globalization;
using Denon.App.Desktop.Infrastructure;
using Denon.App.PluginSdk;

namespace Denon.App.Desktop.ViewModels;

/// <summary>
/// The form on the Plugins page for an action that takes input: one field per
/// <see cref="PluginActionDescriptor.Parameters"/> entry. <see cref="TryBuild"/> checks the values and gives the
/// parameter dictionary the action reads (values as invariant strings; empty optional fields are left out).
/// </summary>
public sealed class PluginActionForm : ObservableObject
{
    private string _error = string.Empty;

    public PluginActionForm(PluginActionDescriptor action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Action = action;
        Fields = (action.Parameters ?? [])
            .Where(static p => !string.IsNullOrWhiteSpace(p.Name))
            .Select(static p => new PluginActionField(p))
            .ToList();
    }

    public PluginActionDescriptor Action { get; }

    public IReadOnlyList<PluginActionField> Fields { get; }

    public string Title => Action.DisplayName;

    public string Description => Action.Description;

    /// <summary>What is wrong with the values, or empty.</summary>
    public string Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => Error.Length > 0;

    /// <summary>Checks every field. True gives the parameters to run the action with; false sets <see cref="Error"/>.</summary>
    public bool TryBuild(out IReadOnlyDictionary<string, string> parameters)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var field in Fields)
        {
            var problem = field.Validate(out var value);
            if (problem is not null)
            {
                problems.Add(problem);
            }
            else if (value is not null)
            {
                values[field.Name] = value;
            }
        }

        Error = string.Join(" ", problems);
        parameters = values;
        return problems.Count == 0;
    }
}

/// <summary>One input of a <see cref="PluginActionForm"/>.</summary>
public sealed class PluginActionField : ObservableObject
{
    public const string Unset = "";
    public const string True = "true";
    public const string False = "false";

    private static readonly PluginActionFieldChoice NotSet = new(Unset, "Not set");
    private static readonly PluginActionFieldChoice Yes = new(True, "Yes");
    private static readonly PluginActionFieldChoice No = new(False, "No");

    private string _value = string.Empty;
    private bool _hasError;

    public PluginActionField(PluginActionParameter parameter)
    {
        Name = parameter.Name.Trim();
        Kind = parameter.Type?.Trim().ToLowerInvariant() switch
        {
            "integer" => PluginActionFieldKind.Integer,
            "number" => PluginActionFieldKind.Number,
            "boolean" => PluginActionFieldKind.Boolean,
            _ => PluginActionFieldKind.Text,
        };
        Description = parameter.Description ?? string.Empty;
        IsRequired = parameter.Required;
        if (Kind == PluginActionFieldKind.Boolean)
        {
            // A required yes/no starts at "no"; an optional one is not sent until it is set.
            Choices = IsRequired ? [No, Yes] : [NotSet, Yes, No];
            _value = IsRequired ? False : Unset;
        }
    }

    public string Name { get; }

    public PluginActionFieldKind Kind { get; }

    public string Description { get; }

    public bool IsRequired { get; }

    /// <summary>"level *" for a required field.</summary>
    public string Label => IsRequired ? Name + " *" : Name;

    /// <summary>"whole number", "number", "yes or no" or "text", shown beside the field.</summary>
    public string Hint => Kind switch
    {
        PluginActionFieldKind.Integer => "whole number",
        PluginActionFieldKind.Number => "number",
        PluginActionFieldKind.Boolean => "yes or no",
        _ => "text",
    };

    public bool IsBoolean => Kind == PluginActionFieldKind.Boolean;

    public bool IsTextEntry => !IsBoolean;

    /// <summary>The values of a yes/no field ("" = not sent).</summary>
    public IReadOnlyList<PluginActionFieldChoice> Choices { get; } = [];

    public string Value
    {
        get => _value;
        set
        {
            if (SetProperty(ref _value, value ?? string.Empty))
            {
                HasError = false;
            }
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    /// <summary>
    /// Null when the value is fine (<paramref name="value"/> is what to send, or null to send nothing); else the
    /// problem in one short sentence.
    /// </summary>
    public string? Validate(out string? value)
    {
        var text = Value.Trim();
        value = null;
        if (text.Length == 0)
        {
            HasError = IsRequired;
            return IsRequired ? $"{Name} is needed." : null;
        }

        switch (Kind)
        {
            case PluginActionFieldKind.Integer when !long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole):
            case PluginActionFieldKind.Number when !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var _):
            case PluginActionFieldKind.Boolean when text is not (True or False):
                HasError = true;
                return $"{Name} must be a {Hint}.";
            case PluginActionFieldKind.Integer:
                value = long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                break;
            default:
                value = text;
                break;
        }

        HasError = false;
        return null;
    }
}

/// <summary>One value of a yes/no field: what is sent, and what the list shows.</summary>
public sealed record PluginActionFieldChoice(string Value, string Label);

public enum PluginActionFieldKind
{
    Text,
    Integer,
    Number,
    Boolean,
}
