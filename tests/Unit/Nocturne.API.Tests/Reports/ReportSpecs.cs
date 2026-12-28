using System.Text.Json;
using Nocturne.API.Reports;

namespace Nocturne.API.Tests.Reports;

/// <summary>Validated specs for the tests that run or read one; an invalid spec throws with the validation errors.</summary>
internal static class ReportSpecs
{
    public static ReportSpec Spec(string json, bool useMmol = false) =>
        RecordDatasetTests.Validator.Validate(JsonDocument.Parse(json).RootElement, useMmol).ValidSpec();

    public static ReportSpec ValidSpec(this ReportSpecValidation validation) =>
        validation is { IsValid: true, Spec: { } spec }
            ? spec
            : throw new InvalidOperationException("The test spec is not valid: " + string.Join("; ", validation.Errors));
}
