using Nocturne.Services.Push;

await PushHost.Build(WebApplication.CreateBuilder(args)).RunAsync();
