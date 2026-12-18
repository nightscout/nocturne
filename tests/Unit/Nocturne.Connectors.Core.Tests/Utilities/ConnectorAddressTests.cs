using FluentAssertions;
using Nocturne.Connectors.Core.Utilities;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Utilities;

/// <summary>
///     A connector's address can carry its credential in the path or the query, so each form that is
///     stored, shown or logged is checked for what it leaves out.
/// </summary>
public class ConnectorAddressTests
{
    private const string Prefixed = "https://nscout.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI";

    [Fact]
    public void A_host_without_a_scheme_is_read_as_https()
    {
        ConnectorAddress.Resolve("ns.example.com/site", "Test").Base.Should().Be("https://ns.example.com/site");
    }

    [Theory]
    [InlineData("https://ns.example", "https://ns.example")]
    [InlineData("https://ns.example/nightscout/", "https://ns.example/nightscout")]
    [InlineData("https://ns.example/a/b//", "https://ns.example/a/b")]
    [InlineData("https://ns.example/nightscout?token=synthetic-token#section", "https://ns.example/nightscout")]
    [InlineData("https://user:pass@ns.example/nightscout", "https://ns.example/nightscout")]
    [InlineData("http://ns.example:1337/nightscout", "http://ns.example:1337/nightscout")]
    [InlineData("https://ns.example:443/nightscout", "https://ns.example/nightscout")]
    [InlineData("https://ns.example/night%20scout", "https://ns.example/night%20scout")]
    [InlineData("  https://ns.example/nightscout  ", "https://ns.example/nightscout")]
    [InlineData("ns.example", "https://ns.example")]
    [InlineData("ns.example:1337/nightscout", "https://ns.example:1337/nightscout")]
    public void The_base_keeps_scheme_host_port_and_path(string url, string expected)
    {
        ConnectorAddress.TryResolve(url, out var address).Should().BeTrue();

        address!.Base.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://ns.example/nightscout")]
    [InlineData("file:/etc/passwd")]
    [InlineData("/nightscout")]
    [InlineData("ns.example:notaport")]
    public void An_address_that_is_not_http_or_https_is_not_resolved(string? url)
    {
        ConnectorAddress.TryResolve(url, out var address).Should().BeFalse();

        address.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://ns.example.com")]
    public void A_url_that_is_not_http_is_refused(string url)
    {
        var act = () => ConnectorAddress.Resolve(url, "Test");

        act.Should().Throw<InvalidOperationException>().WithMessage("Test URL*");
    }

    [Theory]
    [InlineData("https://ns.example/", "https://ns.example")]
    [InlineData("https://ns.example/nightscout/?token=synthetic-token", "https://ns.example/nightscout")]
    [InlineData("https://user:pass@NS.example/nightscout#section", "https://ns.example/nightscout")]
    [InlineData("ns.example/nightscout", "https://ns.example/nightscout")]
    [InlineData("ftp://ns.example/nightscout?token=synthetic-token", "ftp://ns.example/nightscout")]
    [InlineData("not an address#section", "not an address")]
    [InlineData("not an address", "not an address")]
    [InlineData("ftp://user:pass@ns.example/nightscout?token=synthetic-token", "ftp://ns.example/nightscout")]
    [InlineData("ftp://user@ns.example", "ftp://ns.example")]
    [InlineData("ftp://ns.example/a@b", "ftp://ns.example/a@b")]
    [InlineData("user:pass@not an address/nightscout", "not an address/nightscout")]
    [InlineData("/user:pass@x", "/user:pass@x")]
    [InlineData("/x", "/x")]
    [InlineData("@ns.example/x", "https://ns.example/x")]
    [InlineData("@host:abc/x", "host:abc/x")]
    [InlineData("", "")]
    public void Display_never_carries_a_query_user_info_or_fragment(string configured, string expected)
    {
        ConnectorAddress.Display(configured).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://ns.example.com", "ns.example.com")]
    [InlineData("https://ns.example.com/", "ns.example.com")]
    [InlineData("https://NS.example.com:443/", "ns.example.com")]
    [InlineData("http://ns.example.com:80", "ns.example.com")]
    [InlineData("http://ns.example.com:1337", "ns.example.com:1337")]
    [InlineData("https://ns.example.com/s3cr3t", "ns.example.com/…")]
    [InlineData("https://ns.example.com/s3cr3t/", "ns.example.com/…")]
    [InlineData("https://ns.example.com:8443/s3cr3t/api", "ns.example.com:8443/…")]
    [InlineData("https://ns.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI", "ns.example.com/…")]
    [InlineData("https://ns.example.com/?token=synthetic-token", "ns.example.com")]
    [InlineData("https://ns.example.com/s3cr3t?token=synthetic-token#x", "ns.example.com/…")]
    [InlineData("https://user:pass@ns.example.com/s3cr3t", "ns.example.com/…")]
    [InlineData("https://user:pass@ns.example.com", "ns.example.com")]
    [InlineData("ns.example.com", "ns.example.com")]
    [InlineData("ns.example.com:1337/s3cr3t", "ns.example.com:1337/…")]
    [InlineData("not an address", "not an address")]
    [InlineData("user:pass@not an address/s3cr3t?token=synthetic-token", "not an address/…")]
    [InlineData("ftp://user:pass@ns.example.com/s3cr3t", "ns.example.com/…")]
    [InlineData(@"https://ns.example.com\s3cr3t", "ns.example.com/…")]
    [InlineData(@"ns.example.com\s3cr3t", "ns.example.com/…")]
    [InlineData(@"ftp://ns.example.com\s3cr3t", "ns.example.com/…")]
    [InlineData("?token=synthetic-token", "")]
    [InlineData("/s3cr3t", "/…")]
    [InlineData("://user:pass@ns.example.com/s3cr3t", "ns.example.com/…")]
    [InlineData("://ns.example", "ns.example")]
    public void Shown_keeps_host_and_port_and_marks_any_path_without_showing_it(string configured, string expected)
    {
        var shown = ConnectorAddress.Shown(configured);

        shown.Should().Be(expected);
        shown.Should().NotContainAny("s3cr3t", "AGYL", "token", "user", "pass", "?", "#", @"\");
        shown.Split('/').Skip(1).Should().HaveCountLessThanOrEqualTo(1).And.OnlyContain(path => path == "…");
    }

    [Theory]
    [InlineData("https://ns.example.com", "https://ns.example.com")]
    [InlineData("https://ns.example.com/", "https://ns.example.com")]
    [InlineData("http://ns.example.com:1337/?token=synthetic-token", "http://ns.example.com:1337")]
    [InlineData("https://ns.example.com/s3cr3t", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/s3cr3t/?token=synthetic-token", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/v2/s3cr3t", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/s3cr3t/socket.io", "https://ns.example.com/…")]
    [InlineData("https://user:pass@ns.example.com/s3cr3t", "https://ns.example.com/…")]
    [InlineData("http://[::1]:8080/s3cr3t", "http://[::1]:8080/…")]
    public void ShownBase_shows_the_origin_and_marks_a_path_even_when_it_is_shaped_like_a_route(
        string configured,
        string expected)
    {
        var shown = ConnectorAddress.Resolve(configured, "Test").ShownBase;

        shown.Should().Be(expected);
        shown.Should().NotContainAny("s3cr3t", "token", "user", "pass", "?");
    }

    [Theory]
    [InlineData("https://ns.example.com", true)]
    [InlineData("https://ns.example.com/", true)]
    [InlineData("http://localhost:1337", true)]
    [InlineData("ns.example.com:1337", true)]
    [InlineData("HTTPS://NS.Example.com", true)]
    [InlineData("https://ns.example.com:443", true)]
    [InlineData("http://ns.example.com:80/", true)]
    [InlineData("ns.example.com:443", true)]
    [InlineData("http://ns.example.com:443", true)]
    [InlineData("https://ns.example.com:443/s3cr3t", false)]
    [InlineData("https://ns.example.com:443?token=synthetic-token", false)]
    [InlineData("https://user:pass@ns.example.com:443", false)]
    [InlineData("https://ns.example.com/s3cr3t", false)]
    [InlineData("https://ns.example.com/s3cr3t/..", false)]
    [InlineData("https://ns.example.com/s3cr3t/%2E%2E", false)]
    [InlineData("https://ns.example.com/?token=synthetic-token", false)]
    [InlineData("https://ns.example.com/#s3cr3t", false)]
    [InlineData("https://user:pass@ns.example.com", false)]
    [InlineData("user:pass@ns.example.com", false)]
    [InlineData("", false)]
    [InlineData("ftp://ns.example.com", false)]
    public void HoldsOnlyOrigin_is_true_only_for_an_address_with_nothing_after_its_origin(string url, bool expected)
    {
        ConnectorAddress.HoldsOnlyOrigin(url).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://ns.example.com:443", "https://ns.example.com")]
    [InlineData("https://ns.example.com:443/", "https://ns.example.com")]
    [InlineData("http://ns.example.com:80", "http://ns.example.com")]
    [InlineData("ns.example.com:443", "https://ns.example.com")]
    [InlineData("http://[::1]:80", "http://[::1]")]
    [InlineData("https://ns.example.com", "https://ns.example.com")]
    [InlineData("ns.example.com", "ns.example.com")]
    [InlineData("http://ns.example.com:443", "http://ns.example.com:443")]
    [InlineData("https://ns.example.com:8443", "https://ns.example.com:8443")]
    [InlineData("https://ns.example.com:443/s3cr3t", "https://ns.example.com:443/s3cr3t")]
    [InlineData("https://user:pass@ns.example.com:443", "https://user:pass@ns.example.com:443")]
    public void StoredForm_drops_only_an_explicit_default_port_from_an_address_with_nothing_after_its_origin(
        string url, string expected)
    {
        ConnectorAddress.StoredForm(url).Should().Be(expected);
    }

    [Fact]
    public void An_address_that_is_blank_is_refused_as_not_configured()
    {
        var act = () => ConnectorAddress.Resolve("  ", "Test");

        act.Should().Throw<InvalidOperationException>().WithMessage("Test URL is not configured");
    }

    [Fact]
    public void A_site_path_and_query_are_held_apart_from_the_origin_and_never_in_it()
    {
        var address = ConnectorAddress.Resolve("https://user:pass@ns.example.com/site//?token=t#frag", "Test");

        address.Origin.Should().Be("https://ns.example.com");
        address.Path.Should().Be("/site");
        address.Base.Should().Be("https://ns.example.com/site");
        address.Query.Should().Be("token=t");
        address.BaseUri.AbsoluteUri.Should().Be("https://ns.example.com/site/?token=t");
    }

    [Fact]
    public void A_site_at_the_root_has_no_path_and_no_query()
    {
        var address = ConnectorAddress.Resolve("https://ns.example.com/", "Test");

        address.Path.Should().BeEmpty();
        address.Query.Should().BeNull();
        address.BaseUri.AbsoluteUri.Should().Be("https://ns.example.com/");
    }

    [Fact]
    public void An_address_read_back_from_its_base_uri_is_the_same_address()
    {
        var address = ConnectorAddress.Of(ConnectorAddress.Resolve(Prefixed + "?token=t", "Test").BaseUri);

        address.Base.Should().Be(Prefixed);
        address.Query.Should().Be("token=t");
    }

    [Fact]
    public void A_base_address_that_is_not_absolute_is_refused()
    {
        var act = () => ConnectorAddress.Of(new Uri("/site", UriKind.Relative));

        act.Should().Throw<ArgumentException>().WithMessage("The base address must be absolute.*");
    }

    [Theory]
    [InlineData("https://user:pass@ns.example.com/s3cr3t?token=t", "https://ns.example.com")]
    [InlineData("https://ns.example.com:443/s3cr3t", "https://ns.example.com")]
    [InlineData("http://ns.example.com:1337/", "http://ns.example.com:1337")]
    [InlineData("http://[::1]:8080/s3cr3t", "http://[::1]:8080")]
    public void The_origin_of_a_request_is_its_scheme_host_and_port(string request, string expected) =>
        ConnectorAddress.OriginOf(new Uri(request)).Should().Be(expected);
}
