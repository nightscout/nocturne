namespace Nocturne.Core.Clinical.Tests;

internal static class Required
{
    /// <summary>The value a calculator may decline to give, which the test expects it to give.</summary>
    public static T Value<T>(this T? value) where T : class
    {
        Assert.NotNull(value);
        return value;
    }
}
