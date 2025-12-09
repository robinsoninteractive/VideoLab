
using VideoLabServer.Models;
using VideoLabServer.Services;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);

// Allow running as a Windows Service
builder.Host.UseWindowsService();

// Configuration
builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
var ffmpegPath = builder.Configuration["FfmpegPath"] ?? "";
var hlsRoot = builder.Configuration["HlsRoot"] ?? "C:\\HLS";
var apiUrls = builder.Configuration["Api:Urls"] ?? "http://0.0.0.0:5000";
var apiKey = builder.Configuration["Api:ApiKey"];

// Logging
builder.Logging.ClearProviders();
builder.Logging.AddConsole();

// DI
builder.Services.AddSingleton(sp =>
{
    var logger = sp.GetRequiredService<ILogger<StreamManager>>();
    return new StreamManager(ffmpegPath, hlsRoot, logger);
});
builder.Services.AddSingleton(builder.Configuration.GetSection("Streams").Get<List<StreamConfig>>() ?? new List<StreamConfig>());
builder.Services.AddHostedService<VideoLabServer.Worker>();

// Kestrel URLs
builder.WebHost.UseUrls(apiUrls);

var app = builder.Build();

// Simple API key protection (optional)
bool RequireKey(HttpContext ctx)
{
    if (string.IsNullOrWhiteSpace(apiKey)) return true; // disabled
    var key = ctx.Request.Headers["X-API-Key"].FirstOrDefault()
              ?? ctx.Request.Query["key"].FirstOrDefault();
    return string.Equals(key, apiKey, StringComparison.Ordinal);
}

// Static files: serve HLS root under /hls and files under /files
var provider = new FileExtensionContentTypeProvider();
provider.Mappings[".m3u8"] = "application/vnd.apple.mpegurl";
provider.Mappings[".ts"] = "video/MP2T";

app.MapGet("/", () => Results.Ok("VideoLabServer up"));

app.MapGet("/status", (StreamManager mgr) =>
{
    var names = mgr.GetActiveNames();
    return Results.Ok(new { active = names });
});

app.MapPost("/start/{name}", (HttpContext ctx, string name, StreamManager mgr, List<StreamConfig> configs) =>
{
    if (!RequireKey(ctx)) return Results.Unauthorized();
    


    var config = configs.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    if (config is null)
        return Results.NotFound(new { error = "Stream not found in configuration." });

    mgr.StartStream(config);
    return Results.Ok(new { started = name, output = config.OutputDir });
});

app.MapPost("/start", async (HttpContext ctx, StreamManager mgr) =>
{
    if (!RequireKey(ctx)) return Results.Unauthorized();


    var req = await ctx.Request.ReadFromJsonAsync<StreamConfig>();
    //if (req is null || string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.RtspUrl))
        //return Results.BadRequest(new { error = "Provide Name and RtspUrl." });

    //var outputDir = mgr.ResolveOutputDir(req.OutputDir, req.Name);
    //var cfg = new StreamConfig { Name = req.Name, RtspUrl = req.RtspUrl, OutputDir = outputDir };
    //mgr.StartStream(cfg);
    //return Results.Ok(new { started = req.Name, output = outputDir });
    return Results.Ok(req); 
});

app.MapPost("/stop/{name}", (HttpContext ctx, string name, StreamManager mgr) =>
{
    if (!RequireKey(ctx)) return Results.Unauthorized();
    var mp4 = mgr.StopStream(name);
    return mp4 is null
        ? Results.Ok(new { stopped = name, message = "Stopped; no segments to export." })
        : Results.Ok(new { stopped = name, mp4 });
});

// Static file endpoints
app.MapGet("/hls/{*path}", (HttpContext ctx, string path) =>
{
    var full = Path.Combine(hlsRoot, path);
    if (!File.Exists(full)) return Results.NotFound();
    return Results.Stream(File.OpenRead(full), contentType: provider.TryGetContentType(full, out var ct) ? ct : "application/octet-stream");
});

app.MapGet("/files/{name}/final.mp4", (string name) =>
{
    var full = Path.Combine(hlsRoot, name, "final.mp4");
    return File.Exists(full)
        ? Results.File(full, contentType: "video/mp4", fileDownloadName: $"{name}.mp4")
        : Results.NotFound();
});

app.Run();
