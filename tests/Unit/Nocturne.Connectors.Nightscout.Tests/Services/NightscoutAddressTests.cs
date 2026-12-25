using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
///     A Nightscout behind a reverse proxy can be served under a path that is itself the credential,
///     so a request that loses the path reaches a site that does not let it in.
/// </summary>
public class NightscoutAddressTests
{
    private const string Prefixed = "https://nscout.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI";

    [Theory]
    [InlineData(Prefixed)]
    [InlineData(Prefixed + "/")]
    [InlineData(Prefixed + "//")]
    public void A_sub_path_is_kept_however_the_url_ends(string url)
    {
        var address = NightscoutAddress.Resolve(url);

        address.Base.Should().Be(Prefixed);
        address.For("api/v1/entries.json?count=1")
            .Should().Be(Prefixed + "/api/v1/entries.json?count=1");
        address.For("/api/v1/entries.json?count=1")
            .Should().Be(Prefixed + "/api/v1/entries.json?count=1", "a rooted path is still under the site");
    }

    [Fact]
    public void A_site_at_the_root_reads_as_before()
    {
        var address = NightscoutAddress.Resolve("https://ns.example.com/");

        address.Base.Should().Be("https://ns.example.com");
        address.For("/api/v1/profile.json").Should().Be("https://ns.example.com/api/v1/profile.json");
        address.Query.Should().BeNull();
        address.Token.Should().BeNull();
    }

    [Fact]
    public void The_query_goes_with_every_request()
    {
        var address = NightscoutAddress.Resolve(Prefixed + "/?token=reader-abc123&key=x%20y");

        address.Base.Should().Be(Prefixed);
        address.Token.Should().Be("reader-abc123");
        address.For("/api/v1/profile.json")
            .Should().Be(Prefixed + "/api/v1/profile.json?token=reader-abc123&key=x%20y");
        address.For("/api/v1/entries.json?count=1")
            .Should().Be(Prefixed + "/api/v1/entries.json?count=1&token=reader-abc123&key=x%20y");
    }

    [Fact]
    public void User_info_is_dropped_so_what_may_be_logged_carries_no_credential()
    {
        var address = NightscoutAddress.Resolve("https://user:pass@nscout.example.com/site?token=t");

        address.Base.Should().Be("https://nscout.example.com/site");
        address.Origin.Should().Be("https://nscout.example.com");
        address.BaseUri.AbsoluteUri.Should().Be("https://nscout.example.com/site/?token=t");
    }

    [Fact]
    public void An_address_read_back_from_its_base_uri_is_the_same_address()
    {
        var address = NightscoutAddress.Of(NightscoutAddress.Resolve(Prefixed + "?token=t").BaseUri);

        address.Base.Should().Be(Prefixed);
        address.For("api/v1/status").Should().Be(Prefixed + "/api/v1/status?token=t");
    }

    [Fact]
    public void A_fragment_is_not_sent()
    {
        NightscoutAddress.Resolve(Prefixed + "/#/report").For("/api/v1/status.json")
            .Should().Be(Prefixed + "/api/v1/status.json");
    }

    [Fact]
    public void The_socket_endpoint_is_under_the_site_path()
    {
        var address = NightscoutAddress.Resolve(Prefixed + "/");

        address.Origin.Should().Be("https://nscout.example.com");
        address.SocketIoPath.Should().Be("/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/socket.io");
        NightscoutAddress.Resolve("https://ns.example.com").SocketIoPath.Should().Be("/socket.io");
    }

    [Theory]
    [InlineData("https://ns.example.com/api/v1/status.json", "https://ns.example.com/api/v1/status.json")]
    [InlineData("https://ns.example.com:443/api/v1/status.json", "https://ns.example.com/api/v1/status.json")]
    [InlineData("http://ns.example.com:1337/pebble?units=mgdl", "http://ns.example.com:1337/pebble")]
    [InlineData("https://ns.example.com/s3cr3t/api/v1/status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://ns.example.com/s3cr3t/pebble", "https://ns.example.com/…/pebble")]
    [InlineData("https://ns.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/api/v3/entries", "https://ns.example.com/…/api/v3/entries")]
    [InlineData("https://ns.example.com/a/b/c/api/v1/status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://ns.example.com/api/s3cr3t/api/v1/status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://ns.example.com/s3cr3t/api/api/v1/status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://ns.example.com/pebble/s3cr3t/socket.io/", "https://ns.example.com/…/socket.io")]
    [InlineData("https://ns.example.com/S3CR3T/API/v1/status.json", "https://ns.example.com/…/API/v1/status.json")]
    [InlineData("https://ns.example.com/s3cr3t/api/v1/entries.json?count=1&token=synthetic-token", "https://ns.example.com/…/api/v1/entries.json")]
    [InlineData("https://ns.example.com/s3cr3t/socket.io/?EIO=4&transport=polling&token=synthetic-token", "https://ns.example.com/…/socket.io")]
    [InlineData("https://user:pass@ns.example.com/s3cr3t/api/v1/status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://user:pass@ns.example.com/api/v1/status.json", "https://ns.example.com/api/v1/status.json")]
    [InlineData("http://[::1]:8080/s3cr3t/socket.io/?EIO=4", "http://[::1]:8080/…/socket.io")]
    [InlineData("http://[::1]:8080/api/v1/status.json", "http://[::1]:8080/api/v1/status.json")]
    [InlineData(@"https://ns.example.com/s3cr3t\api\v1\status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://ns.example.com/s3cr3t/entries", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/s3cr3t", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/s3cr3t/?token=synthetic-token", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/s3cr3t/login", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/v1x/s3cr3t/status", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/v1x/s3cr3t/api/v2/status.json", "https://ns.example.com/…/api/v2/status.json")]
    [InlineData("https://ns.example.com/s3cr3t/socket.io/login", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/s3cr3t/pebble/login", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/s3cr3t/api", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/api/v1/s3cr3t/api/v1/status.json", "https://ns.example.com/…/api/v1/status.json")]
    [InlineData("https://ns.example.com/s3cr3t", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com/s3cr3t/", "https://ns.example.com/…")]
    [InlineData("https://ns.example.com", "https://ns.example.com")]
    [InlineData("https://ns.example.com/", "https://ns.example.com")]
    [InlineData("https://ns.example.com/?token=synthetic-token", "https://ns.example.com")]
    public void ShownRequest_keeps_the_origin_and_the_route_and_marks_what_lies_between_without_showing_it(
        string request,
        string expected)
    {
        var shown = NightscoutAddress.ShownRequest(new Uri(request));

        shown.Should().Be(expected);
        shown.Should().NotContainAny("s3cr3t", "S3CR3T", "AGYL", "token", "user", "pass", "?", "#", "a/b/c", @"\");
    }

    [Fact]
    public void An_address_that_is_not_http_is_refused_in_terms_of_a_Nightscout_url()
    {
        var act = () => NightscoutAddress.Resolve("ftp://ns.example.com");

        act.Should().Throw<InvalidOperationException>().WithMessage("Nightscout URL*");
        NightscoutAddress.TryResolve("ftp://ns.example.com", out var address).Should().BeFalse();
        address.Should().BeNull();
    }
}
