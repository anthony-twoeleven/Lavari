using System.Globalization;
using Lavari.Contracts.Business;

namespace Lavari.Components.State;

/// <summary>
/// Mutable UI draft for editing a single product/line-item attribute inside a modal form.
/// </summary>
public sealed class ProductAttributeEditorDraft
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string ValueType { get; set; } = ProductAttributeValueTypes.Text;
    public string? Unit { get; set; }

    public ProductAttributeEditorDraft Clone() => new()
    {
        Key = Key,
        Label = Label,
        Value = Value,
        ValueType = ValueType,
        Unit = Unit
    };

    public bool HasSameValuesAs(ProductAttributeEditorDraft other) =>
        string.Equals(Label.Trim(), other.Label.Trim(), StringComparison.Ordinal) &&
        string.Equals(Value.Trim(), other.Value.Trim(), StringComparison.Ordinal) &&
        string.Equals(ValueType, other.ValueType, StringComparison.Ordinal) &&
        string.Equals(
            string.IsNullOrWhiteSpace(Unit) ? null : Unit.Trim(),
            string.IsNullOrWhiteSpace(other.Unit) ? null : other.Unit.Trim(),
            StringComparison.Ordinal);
}

public static class ProductAttributeEditorHelper
{
    public const int MaxAttributes = 25;
    public const int MaxKeyLength = 80;
    public const int MaxLabelLength = 100;
    public const int MaxValueLength = 500;
    public const int MaxUnitLength = 40;

    public static ProductAttributeEditorDraft FromDto(ProductAttributeDto attribute) => new()
    {
        Key = attribute.Key,
        Label = attribute.Label,
        Value = attribute.Value,
        ValueType = ProductAttributeValueTypes.IsSupported(attribute.ValueType)
            ? attribute.ValueType
            : ProductAttributeValueTypes.Text,
        Unit = attribute.Unit
    };

    public static bool IsValidKey(string? key)
        => !string.IsNullOrWhiteSpace(key) &&
           key.Length <= MaxKeyLength &&
           char.IsAsciiLetterOrDigit(key[0]) &&
           key.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public static string BuildKeyFromLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return "attribute";
        }

        var buffer = new char[label.Length];
        var length = 0;
        var lastWasDash = false;
        foreach (var raw in label.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(raw) || raw == '_')
            {
                buffer[length++] = raw;
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                buffer[length++] = '-';
                lastWasDash = true;
            }
        }

        var key = new string(buffer, 0, length).TrimStart('-', '_').TrimEnd('-');
        if (key.Length > MaxKeyLength)
        {
            key = key[..MaxKeyLength].TrimEnd('-');
        }

        return key.Length > 0 && char.IsAsciiLetterOrDigit(key[0]) ? key : "attribute";
    }

    public static string ResolveUniqueKey(string? existingKey, string? label, IEnumerable<string> otherKeys)
    {
        var baseKey = IsValidKey(existingKey) ? existingKey! : BuildKeyFromLabel(label);
        var used = new HashSet<string>(
            otherKeys.Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.OrdinalIgnoreCase);

        if (!used.Contains(baseKey))
        {
            return baseKey;
        }

        var suffix = 2;
        while (true)
        {
            var suffixText = $"-{suffix++}";
            var maxBaseLen = Math.Max(1, MaxKeyLength - suffixText.Length);
            var trimmedBase = baseKey.Length > maxBaseLen ? baseKey[..maxBaseLen].TrimEnd('-') : baseKey;
            if (trimmedBase.Length == 0)
            {
                trimmedBase = "attribute";
            }

            var candidate = trimmedBase + suffixText;
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    public static bool TryValidateAndNormalize(
        ProductAttributeEditorDraft draft,
        IEnumerable<string> otherKeys,
        out ProductAttributeDto? normalized,
        out string? errorMessage)
    {
        normalized = null;
        errorMessage = null;

        var label = draft.Label.Trim();
        if (string.IsNullOrWhiteSpace(label))
        {
            errorMessage = "Enter a label for this attribute.";
            return false;
        }

        if (label.Length > MaxLabelLength || label.Contains('\n') || label.Contains('\r'))
        {
            errorMessage = $"Label must be a single line of at most {MaxLabelLength} characters.";
            return false;
        }

        var value = draft.Value.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            errorMessage = "Enter a value for this attribute.";
            return false;
        }

        if (value.Length > MaxValueLength || value.Contains('\n') || value.Contains('\r'))
        {
            errorMessage = $"Value must be a single line of at most {MaxValueLength} characters.";
            return false;
        }

        var valueType = draft.ValueType;
        if (!ProductAttributeValueTypes.IsSupported(valueType))
        {
            errorMessage = "Select a supported attribute type.";
            return false;
        }

        switch (valueType)
        {
            case ProductAttributeValueTypes.Number:
                if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    errorMessage = "Enter a valid number (for example 120 or 12.5).";
                    return false;
                }
                break;

            case ProductAttributeValueTypes.Url:
                if (!IsSafeHttpUrl(value))
                {
                    errorMessage = "Enter a valid http:// or https:// URL without embedded credentials.";
                    return false;
                }
                break;

            case ProductAttributeValueTypes.Date:
                if (!TryParseIsoDate(value, out _))
                {
                    errorMessage = "Enter a valid date in YYYY-MM-DD format.";
                    return false;
                }
                break;
        }

        var unit = string.IsNullOrWhiteSpace(draft.Unit) ? null : draft.Unit.Trim();
        if (unit is not null && (unit.Length > MaxUnitLength || unit.Contains('\n') || unit.Contains('\r')))
        {
            errorMessage = $"Unit must be a single line of at most {MaxUnitLength} characters.";
            return false;
        }

        var resolvedKey = ResolveUniqueKey(draft.Key, label, otherKeys);
        normalized = new ProductAttributeDto
        {
            Key = resolvedKey,
            Label = label,
            Value = value,
            ValueType = valueType,
            Unit = unit
        };
        return true;
    }

    public static string InputTypeFor(string? valueType) => valueType switch
    {
        ProductAttributeValueTypes.Number => "number",
        ProductAttributeValueTypes.Url => "url",
        ProductAttributeValueTypes.Date => "date",
        _ => "text"
    };

    public static string TypeDisplayName(string? valueType) => valueType switch
    {
        ProductAttributeValueTypes.Number => "Number",
        ProductAttributeValueTypes.Url => "URL",
        ProductAttributeValueTypes.Date => "Date",
        _ => "Text"
    };

    public static bool IsSafeHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        string.IsNullOrEmpty(uri.UserInfo);

    public static bool TryParseIsoDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(
            value?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
}
