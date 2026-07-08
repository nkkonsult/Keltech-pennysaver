using Pennysaver.Data;
using Pennysaver.PennyLane;
using Pennysaver.Storage.S3;
using Pennysaver.Web.Components;
using Pennysaver.Worker;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddPennysaverData(builder.Configuration);
builder.Services.AddPennysaverPennyLane();
builder.Services.AddPennysaverS3();
builder.Services.AddPennysaverWorker();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
