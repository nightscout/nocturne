using System.Text;
using FluentAssertions;
using Nocturne.API.Helpers;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

/// <summary>The forms Nightscout 15.0.9's <c>body-parser</c> reads, each with what <c>qs</c> makes of it.</summary>
[Trait("Category", "Unit")]
public class LegacyFormBodyTests
{
    [Theory]
    [InlineData("", "{}")]
    [InlineData("sgv=120&type=sgv", """{"sgv":"120","type":"sgv"}""")]
    [InlineData("notes=a+b%26c&device", """{"notes":"a b\u0026c","device":""}""")]
    [InlineData("pump[battery][percent]=60&pump[reservoir]=5", """{"pump":{"battery":{"percent":"60"},"reservoir":"5"}}""")]
    [InlineData("pump%5Breservoir%5D=5", """{"pump":{"reservoir":"5"}}""")]
    [InlineData("foods[1][name]=B&foods[0][name]=A&foods[0][gi]=2", """{"foods":[{"name":"A","gi":"2"},{"name":"B"}]}""")]
    [InlineData("a[]=1&a[]=2", """{"a":["1","2"]}""")]
    [InlineData("a=1&a=2", """{"a":["1","2"]}""")]
    [InlineData("a[0]=1&a[x]=2", """{"a":{"0":"1","x":"2"}}""")]
    [InlineData("foods[][name]=a&foods[][carbs]=1", """{"foods":[{"name":"a","carbs":"1"}]}""")]
    [InlineData("a[1000]=x", """{"a":{"1000":"x"}}""")]
    [InlineData("a[b=1", """{"a[b":"1"}""")]
    [InlineData("[0][sgv]=1", """{"0":{"sgv":"1"}}""")]
    public void A_form_is_read_as_the_object_it_spells(string form, string json) =>
        Encoding.UTF8.GetString(LegacyFormBody.ToJson(form)).Should().Be(json);

    [Fact]
    public void A_form_too_deep_or_with_too_many_fields_is_refused()
    {
        FluentActions.Invoking(() => LegacyFormBody.ToJson("a" + string.Concat(Enumerable.Repeat("[b]", 40)) + "=1"))
            .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => LegacyFormBody.ToJson(string.Concat(Enumerable.Repeat("a=1&", 50_001))))
            .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => LegacyFormBody.ToJson(string.Concat(
                Enumerable.Range(0, 20_000).Select(i => $"a{i}{string.Concat(Enumerable.Repeat("[b]", 30))}=1&"))))
            .Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData(" {\"sgv\":1}", true)]
    [InlineData("[ {\"sgv\":1}]", true)]
    [InlineData("[0][sgv]=1", false)]
    [InlineData("sgv=1", false)]
    public void A_json_body_under_the_form_type_is_told_from_a_form(string body, bool json) =>
        LegacyFormBody.IsJson(body).Should().Be(json);
}
