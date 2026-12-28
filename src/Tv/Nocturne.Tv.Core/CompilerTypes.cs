namespace System.Runtime.CompilerServices;

/// <summary>The type the compiler needs for <c>init</c> and records, which netstandard2.0 lacks.</summary>
internal static class IsExternalInit;

/// <summary>The attributes the compiler needs for <c>required</c>.</summary>
[AttributeUsage(AttributeTargets.All, Inherited = false)]
internal sealed class RequiredMemberAttribute : Attribute;

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
internal sealed class CompilerFeatureRequiredAttribute(string featureName) : Attribute
{
    public string FeatureName { get; } = featureName;
}
