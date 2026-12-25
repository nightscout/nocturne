using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class SignInRefusalTests
{
    [Theory]
    [InlineData(SignInRefusal.NotAMember, "not_a_member")]
    [InlineData(SignInRefusal.RemoteAccount, "remote_account")]
    [InlineData(SignInRefusal.SubjectNotFound, "subject_not_found")]
    [InlineData(SignInRefusal.FactorRemoved, "factor_removed")]
    public void Each_refusal_keeps_the_name_that_audit_rows_already_hold(SignInRefusal refusal, string name) =>
        refusal.ToWireString().Should().Be(name);
}
