using Lavari.Components.State;
using Lavari.Contracts.Business;
using Xunit;

namespace Lavari.UnitTests;

public sealed class ProductAttributeEditorHelperTests
{
    [Fact]
    public void ResolveUniqueKey_PreservesValidExistingKeyAndDeduplicatesCollisions()
    {
        Assert.Equal("colour-2", ProductAttributeEditorHelper.ResolveUniqueKey("colour-2", "Colour", ["colour"]));
        Assert.Equal("size", ProductAttributeEditorHelper.ResolveUniqueKey(string.Empty, "Size", ["colour"]));
        Assert.Equal("size-2", ProductAttributeEditorHelper.ResolveUniqueKey(string.Empty, "Size", ["size"]));
        Assert.Equal("size-3", ProductAttributeEditorHelper.ResolveUniqueKey(string.Empty, "Size", ["Size", "size-2"]));
        Assert.Equal("seat-height", ProductAttributeEditorHelper.ResolveUniqueKey(string.Empty, "  _Seat / Height! ", []));
    }

    [Fact]
    public void TryValidateAndNormalize_AcceptsValidTypedAttributesAndTrimsValues()
    {
        var textDraft = new ProductAttributeEditorDraft
        {
            Label = " Size ",
            Value = " W2000 x D3000mm ",
            ValueType = ProductAttributeValueTypes.Text,
            Unit = "  "
        };

        Assert.True(ProductAttributeEditorHelper.TryValidateAndNormalize(textDraft, [], out var textDto, out var textError));
        Assert.Null(textError);
        Assert.NotNull(textDto);
        Assert.Equal("size", textDto.Key);
        Assert.Equal("Size", textDto.Label);
        Assert.Equal("W2000 x D3000mm", textDto.Value);
        Assert.Null(textDto.Unit);

        var numDraft = new ProductAttributeEditorDraft
        {
            Label = "Weight",
            Value = "14.5",
            ValueType = ProductAttributeValueTypes.Number,
            Unit = " kg "
        };
        Assert.True(ProductAttributeEditorHelper.TryValidateAndNormalize(numDraft, [], out var numDto, out _));
        Assert.Equal("kg", numDto!.Unit);

        var urlDraft = new ProductAttributeEditorDraft
        {
            Label = "Spec Sheet",
            Value = "https://example.com/specs/chair.pdf",
            ValueType = ProductAttributeValueTypes.Url
        };
        Assert.True(ProductAttributeEditorHelper.TryValidateAndNormalize(urlDraft, [], out var urlDto, out _));
        Assert.Equal("spec-sheet", urlDto!.Key);

        var dateDraft = new ProductAttributeEditorDraft
        {
            Label = "Available From",
            Value = "2026-12-15",
            ValueType = ProductAttributeValueTypes.Date
        };
        Assert.True(ProductAttributeEditorHelper.TryValidateAndNormalize(dateDraft, [], out _, out _));
    }

    [Fact]
    public void TryValidateAndNormalize_RejectsInvalidValuesAndUnsafeUrls()
    {
        var missingLabel = new ProductAttributeEditorDraft { Label = "   ", Value = "Oak" };
        Assert.False(ProductAttributeEditorHelper.TryValidateAndNormalize(missingLabel, [], out _, out var err1));
        Assert.NotNull(err1);

        var badNumber = new ProductAttributeEditorDraft
        {
            Label = "Width",
            Value = "two hundred",
            ValueType = ProductAttributeValueTypes.Number
        };
        Assert.False(ProductAttributeEditorHelper.TryValidateAndNormalize(badNumber, [], out _, out _));

        var jsUrl = new ProductAttributeEditorDraft
        {
            Label = "Link",
            Value = "javascript:alert(1)",
            ValueType = ProductAttributeValueTypes.Url
        };
        Assert.False(ProductAttributeEditorHelper.TryValidateAndNormalize(jsUrl, [], out _, out _));

        var userInfoUrl = new ProductAttributeEditorDraft
        {
            Label = "Link",
            Value = "https://user:pass@example.com/spec",
            ValueType = ProductAttributeValueTypes.Url
        };
        Assert.False(ProductAttributeEditorHelper.TryValidateAndNormalize(userInfoUrl, [], out _, out _));

        var badDate = new ProductAttributeEditorDraft
        {
            Label = "Date",
            Value = "15/12/2026",
            ValueType = ProductAttributeValueTypes.Date
        };
        Assert.False(ProductAttributeEditorHelper.TryValidateAndNormalize(badDate, [], out _, out _));

        var multiline = new ProductAttributeEditorDraft
        {
            Label = "Line1\nLine2",
            Value = "Ok",
            ValueType = ProductAttributeValueTypes.Text
        };
        Assert.False(ProductAttributeEditorHelper.TryValidateAndNormalize(multiline, [], out _, out _));
    }

    [Fact]
    public void DraftHasSameValuesAs_DetectsCleanAndDirtyStates()
    {
        var original = new ProductAttributeEditorDraft
        {
            Key = "size",
            Label = "Size",
            Value = "W2000 x D3000mm",
            ValueType = ProductAttributeValueTypes.Text,
            Unit = null
        };
        var copy = original.Clone();
        Assert.True(copy.HasSameValuesAs(original));

        copy.Unit = "   ";
        Assert.True(copy.HasSameValuesAs(original));

        copy.Value = "W2200 x D3000mm";
        Assert.False(copy.HasSameValuesAs(original));
    }
}
