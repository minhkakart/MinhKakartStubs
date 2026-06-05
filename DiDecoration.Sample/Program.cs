using DiDecoration.Extensions;
using DiDecoration.Sample;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration["SampleOptions:Greeting"] = "Configured greeting from the sample app";
// builder.Services.RegisterDecoratorsGenerated(builder.Configuration);
builder.Services.RegisterDecorators(builder.Configuration);

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new
{
    Name = "DiDecoration sample app",
    ReleaseNotes = "/docs/releases",
    Sample = "/sample"
}));

app.MapGet("/sample", ([FromServices] IWelcomeMessageService messages, [FromServices] SampleApiClient client, IOptions<SampleOptions> options) => Results.Ok(new
{
    ServiceMessage = messages.GetMessage(),
    OptionsGreeting = options.Value.Greeting,
    HttpClientBaseAddress = client.HttpClient.BaseAddress?.ToString(),
    HttpClientTimeoutSeconds = client.HttpClient.Timeout.TotalSeconds
}));

app.MapGet("/sample/hosted-services", ([FromServices] IEnumerable<IHostedService> hostedServices) => Results.Ok(new
{
    HostedServices = hostedServices.Select(service => service.GetType().Name).ToArray()
}));

app.Run();

