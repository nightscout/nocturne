using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nocturne.API.Extensions;

namespace Nocturne.API.Tests.Extensions;

public class ApiKestrelLimitsTests
{
    [Fact]
    public void Direct_uploads_use_the_gateway_body_rate_and_keep_the_api_body_size()
    {
        var options = new KestrelServerOptions();

        ApiKestrelLimits.Configure(options);

        options.Limits.MinRequestBodyDataRate.Should().NotBeNull();
        options.Limits.MinRequestBodyDataRate!.BytesPerSecond.Should().Be(100);
        options.Limits.MinRequestBodyDataRate.GracePeriod.Should().Be(TimeSpan.FromSeconds(60));
        options.Limits.MaxRequestBodySize.Should().Be(100 * 1024 * 1024);
    }

    [Fact]
    public async Task A_slow_upload_reaches_the_API_over_a_real_Kestrel_socket()
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseKestrel()
                .UseUrls("http://127.0.0.1:0")
                .ConfigureKestrel(options => ApiKestrelLimits.Configure(
                    options,
                    new MinDataRate(100, TimeSpan.FromSeconds(2))))
                .Configure(app => app.Run(async context =>
                {
                    using var body = new MemoryStream();
                    await context.Request.Body.CopyToAsync(body);
                    await context.Response.WriteAsync(body.Length.ToString());
                })))
            .StartAsync();
        var address = host.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var uri = new Uri(address);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var response = await client.PostAsync(uri, new StallingContent(2_000, TimeSpan.FromSeconds(3), 50_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("50000");
    }

    private sealed class StallingContent(int head, TimeSpan stall, int total) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(new byte[head]);
            await stream.FlushAsync();
            await Task.Delay(stall);
            await stream.WriteAsync(new byte[total - head]);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = total;
            return true;
        }
    }
}
