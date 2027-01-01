using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Nocturne.Tv.Core.Setup;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class PhonePageTests : IDisposable
{
    private readonly List<(string Address, bool MayAcknowledge)> _entered = [];
    private readonly HttpClient _phone = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private readonly PhonePage _page;
    private PhoneAnswer _answer = new("Not that one.", null);

    public PhonePageTests() => _page = PhonePage.Open(IPAddress.Loopback, (address, mayAcknowledge) =>
    {
        _entered.Add((address, mayAcknowledge));
        return Task.FromResult(_answer);
    })!;

    public void Dispose()
    {
        _page.Dispose();
        _phone.Dispose();
    }

    private Task<HttpResponseMessage> SendAsync(params (string Name, string Value)[] fields) =>
        _phone.PostAsync(_page.Address, new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value))));

    /// <summary>Sends exactly these bytes, and gives what comes back before the page hangs up.</summary>
    private async Task<string> SendRawAsync(string request)
    {
        var address = new Uri(_page.Address);
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port);
        var stream = client.GetStream();
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            client.Client.Shutdown(SocketShutdown.Send);
            return await new StreamReader(stream).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception closed) when (closed is IOException or SocketException)
        {
            return "";
        }
    }

    [Fact]
    public async Task What_was_entered_comes_back_with_what_was_wrong_and_is_never_markup()
    {
        var answer = await SendAsync(("address", " \"><script>é "), ("acknowledge", "on"));

        _entered.Should().Equal(("\"><script>é", true));
        var html = await answer.Content.ReadAsStringAsync();
        html.Should().Contain("Not that one.").And.Contain("value=\"&quot;&gt;&lt;script&gt;&#233;\"").And.Contain(" checked").And.NotContain("<script");
    }

    [Fact]
    public async Task After_it_worked_the_phone_goes_on_however_often_it_asks()
    {
        _answer = new PhoneAnswer(null, "https://alex.example.test/oauth/device?user_code=AB");

        HttpResponseMessage[] answers = [await SendAsync(("address", "alex.example.test")), await SendAsync(("address", "other")), await _phone.GetAsync(_page.Address)];

        answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.SeeOther && a.Headers.Location == new Uri(_answer.Next!));
        _entered.Should().Equal(("alex.example.test", false));
    }

    [Fact]
    public async Task Only_who_knows_the_secret_gets_the_page()
    {
        (await _phone.GetAsync(_page.Address)).StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var other in new[] { new Uri(new Uri(_page.Address), "/").AbsoluteUri, _page.Address + "/", _page.Address[..^1] })
            (await _phone.PostAsync(other, null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        _entered.Should().BeEmpty();
        using var second = PhonePage.Open(IPAddress.Loopback, (_, _) => Task.FromResult(_answer))!;
        new Uri(second.Address).AbsolutePath.Should().NotBe(new Uri(_page.Address).AbsolutePath).And.HaveLength(33);
    }

    [Theory]
    [InlineData("\r\n\r\n")]
    [InlineData("GET\r\n\r\n")]
    [InlineData("half a request")]
    [InlineData("POST {path} HTTP/1.1\r\nContent-Length: 99999999\r\n\r\naddress=a")]
    [InlineData("POST {path} HTTP/1.1\r\nContent-Length: -1\r\n\r\n")]
    [InlineData("POST {path} HTTP/1.1\r\n\r\n&&=&%zz=%&a")]
    [InlineData("DELETE {path} HTTP/1.1\r\n\r\n")]
    public async Task Nonsense_does_not_stop_the_page(string request)
    {
        await SendRawAsync(request.Replace("{path}", new Uri(_page.Address).AbsolutePath));
        await SendRawAsync("GET / HTTP/1.1\r\nX: " + new string('a', 40_000));

        (await _phone.GetAsync(_page.Address)).StatusCode.Should().Be(HttpStatusCode.OK);
        _entered.Should().NotContain(e => e.Address.Length > 0);
    }

    [Theory]
    [InlineData("192.168.68.57", true)]
    [InlineData("10.0.2.15", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("203.0.113.5", false)]
    [InlineData("127.0.0.1", false)]
    public void Only_an_address_of_a_home_network_is_used(string address, bool used) => PhonePage.IsOfHome(IPAddress.Parse(address)).Should().Be(used);

    [Fact]
    public void Without_an_address_there_is_no_page() => PhonePage.Open(null, (_, _) => Task.FromResult(_answer)).Should().BeNull();
}
