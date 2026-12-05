using ResilienceApi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddProviderDemo();
var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.MapGet("/resilience/{mode}/{scenario}", ProviderDemo.RunAsync)
    .WithName("RunResilienceScenario")
    .Produces<DemoResult>()
    .Produces<DemoResult>(429)
    .Produces<DemoResult>(503)
    .Produces<DemoResult>(504)
    .Produces(404);
app.Run();

public partial class Program { }
