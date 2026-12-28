using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Helpers;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

/// <summary>The texts are what the libraries of Nightscout 15.0.9 (csv-stringify, easyxml) write for the same documents.</summary>
[Trait("Category", "Unit")]
public class V3RenderingTests
{
    private const string First = """
        {"identifier":"a1","sgv":120,"ok":true,"no":false,"nul":null,"note":"a \"q\", <b>&\nx","frac":1.5,"big":1796889600000,
         "tags":[1,"x"],"foods":[{"name":"b"}],"pump":{"reservoir":5,"battery":{"percent":60}},"empty":"","entries":[[1,2]]}
        """;

    private static JsonObject Document(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Csv_takes_its_columns_from_the_first_document() =>
        V3Rendering.ToCsv([Document(First), Document("""{"identifier":"a2","sgv":3,"extra":9}""")]).Should().Be(
            "identifier,sgv,ok,no,nul,note,frac,big,tags,foods,pump,empty,entries\n"
            + "a1,120,1,,,\"a \"\"q\"\", <b>&\nx\",1.5,1796889600000,\"[1,\"\"x\"\"]\",\"[{\"\"name\"\":\"\"b\"\"}]\","
            + "\"{\"\"reservoir\"\":5,\"\"battery\"\":{\"\"percent\"\":60}}\",,\"[[1,2]]\"\n"
            + "a2,3,,,,,,,,,,,\n");

    [Fact]
    public void Csv_of_no_documents_is_empty() => V3Rendering.ToCsv([]).Should().BeEmpty();

    [Fact]
    public void Xml_names_the_values_of_an_array_in_the_singular() =>
        V3Rendering.ToXml(new JsonArray(Document(First))).Should().Be(
            """
            <?xml version="1.0" encoding="utf-8"?>
            <items>
              <item>
                <identifier>a1</identifier>
                <sgv>120</sgv>
                <ok>true</ok>
                <no>false</no>
                <nul />
                <note>a "q", &lt;b&gt;&amp;
            x</note>
                <frac>1.5</frac>
                <big>1796889600000</big>
                <tags>
                  <tag>1</tag>
                  <tag>x</tag>
                </tags>
                <foods>
                  <food>
                    <name>b</name>
                  </food>
                </foods>
                <pump>
                  <reservoir>5</reservoir>
                  <battery>
                    <percent>60</percent>
                  </battery>
                </pump>
                <empty />
                <entries>
                  <entry>
                    <item>1</item>
                    <item>2</item>
                  </entry>
                </entries>
              </item>
            </items>
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void Xml_encodes_a_name_that_is_no_element_name_and_drops_what_xml_cannot_hold() =>
        V3Rendering.ToXml(Document("{\"a b\":\"x\\u0001y\"}")).Should().EndWith("<item>\n  <_encoded_YSBi>xy</_encoded_YSBi>\n</item>");

    [Theory]
    [InlineData(null, "application/json")]
    [InlineData("*/*", "application/json")]
    [InlineData("text/*", "text/csv")]
    [InlineData("application/xml;q=0.5, text/csv;q=0.9", "text/csv")]
    [InlineData("text/csv, application/xml", "text/csv")]
    [InlineData("application/xml, text/csv", "application/xml")]
    [InlineData("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", "application/xml")]
    [InlineData("application/json;q=0, */*;q=0.1", "text/csv")]
    [InlineData("text/html", null)]
    [InlineData("application/json;q=0", null)]
    public void The_format_is_the_one_the_request_likes_best(string? accept, string? expected) =>
        V3Rendering.Negotiate(accept is null ? null : [accept]).Should().Be(expected);
}
