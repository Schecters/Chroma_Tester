using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Chroma19036.Core.Plc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Chroma19036.Core.Runtime;
using Chroma19036.Core.Transport;
using Chroma19036.Station.Services;

namespace Chroma19036.Station.Api;

/// <summary>
/// HTTPS API สำหรับ Automation Dashboard — base https://&lt;ip&gt;:8443/api/v1 (สัญญาตาม CLAUDE.md)
///  - ทุก request ต้องมี X-Api-Key (เทียบ constant-time) · X-User / X-User-Name = ผู้สั่ง (บันทึก log)
///  - error = { "error": "ข้อความไทย" } · 400 ค่าผิด · 401 key ผิด · 409 โหมด / สถานะไม่ให้ทำ · 503 ยังไม่ต่อเครื่อง
/// </summary>
public sealed class ApiServer : IAsyncDisposable
{
    readonly StationApp app;
    WebApplication? web;

    public ApiServer(StationApp app) => this.app = app;

    public bool Running { get; private set; }

    public async Task StartAsync(int port, X509Certificate2 cert)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = Array.Empty<string>(),
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            // X-User-Name อาจเป็นภาษาไทย (UTF-8 ตรง ๆ หรือ URL-encoded ก็ได้)
            k.RequestHeaderEncodingSelector = _ => Encoding.UTF8;
            k.Limits.MaxRequestBodySize = 1_000_000;
            k.ListenAnyIP(port, l => l.UseHttps(cert));
        });
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            foreach (var c in StationSettings.JsonCompact.Converters) o.SerializerOptions.Converters.Add(c);
            o.SerializerOptions.NumberHandling = StationSettings.JsonCompact.NumberHandling;
        });
        var w = builder.Build();
        // คำตอบ error ของ ASP.NET ที่ไม่มี body (JSON ผิดรูป / ไม่มี path) → { error } ภาษาไทย
        w.Use(async (ctx, next) =>
        {
            await next(ctx);
            if (ctx.Response.HasStarted || ctx.Response.ContentLength > 0 || ctx.Response.ContentType != null) return;
            var msg = ctx.Response.StatusCode switch
            {
                400 => "ข้อมูลที่ส่งมาไม่ถูกต้อง (JSON / ค่าใน path)",
                404 => "ไม่มี path นี้",
                405 => "method ไม่ถูกต้อง",
                415 => "ต้องส่ง Content-Type: application/json",
                _ => null,
            };
            if (msg != null) await ctx.Response.WriteAsJsonAsync(new { error = msg });
        });
        w.Use(AuthAsync);
        Map(w);
        await w.StartAsync();
        web = w;
        Running = true;
    }

    // ======================================================================
    // X-Api-Key
    // ======================================================================

    async Task AuthAsync(HttpContext ctx, RequestDelegate next)
    {
        var expected = app.Settings.ApiKey;
        var given = ctx.Request.Headers["X-Api-Key"].ToString();
        if (expected.Length == 0)
        {
            await Error(ctx, 401, "ยังไม่ได้ตั้ง API key ที่คอมเทส");
            return;
        }
        // เทียบ hash ความยาวเท่ากันแบบ constant-time (ไม่บอกความยาว key)
        var ok = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
        if (!ok)
        {
            app.Log.Error($"API: X-Api-Key ไม่ถูกต้อง จาก {ctx.Connection.RemoteIpAddress} {ctx.Request.Method} {ctx.Request.Path}");
            await Error(ctx, 401, "API key ไม่ถูกต้อง");
            return;
        }
        await next(ctx);
    }

    static Task Error(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = message });
    }

    static Caller Who(HttpContext ctx)
    {
        static string? H(HttpContext c, string name)
        {
            var v = c.Request.Headers[name].ToString().Trim();
            if (v.Length == 0) return null;
            if (v.Contains('%'))
            {
                try { v = Uri.UnescapeDataString(v); } catch (UriFormatException) { }
            }
            return v.Length > 100 ? v[..100] : v;
        }
        return new Caller("WEB", H(ctx, "X-User"), H(ctx, "X-User-Name"));
    }

    /// <summary>แปลง exception เป็นคำตอบ JSON</summary>
    async Task<IResult> Safe(Func<Task<IResult>> fn)
    {
        try
        {
            return await fn();
        }
        catch (StateConflictException e)
        {
            return Results.Json(new { error = e.Message }, statusCode: 409);
        }
        catch (UserException e)
        {
            return Results.Json(new { error = e.Message }, statusCode: 400);
        }
        catch (NotConnectedException e)
        {
            return Results.Json(new { error = e.Message }, statusCode: 503);
        }
        catch (ScpiTimeoutException e)
        {
            return Results.Json(new { error = e.Message + " — กำลังต่อใหม่" }, statusCode: 503);
        }
        catch (ScpiConnectionException e)
        {
            return Results.Json(new { error = e.Message }, statusCode: 503);
        }
        catch (Exception e)
        {
            app.Log.Error("API: " + e.GetBaseException().Message);
            return Results.Json(new { error = "ผิดพลาด: " + e.GetBaseException().Message }, statusCode: 500);
        }
    }

    static Dictionary<string, string> ToStrings(Dictionary<string, JsonElement>? body)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (body == null) return d;
        foreach (var (k, v) in body)
        {
            d[k] = v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "ON",
                JsonValueKind.False => "OFF",
                _ => throw new UserException($"ค่าของ {k} ต้องเป็นข้อความหรือตัวเลข"),
            };
        }
        return d;
    }

    // ======================================================================
    // routes
    // ======================================================================

    void Map(WebApplication w)
    {
        var api = w.MapGroup("/api/v1");

        api.MapGet("/status", () => Results.Json(app.Status()));

        api.MapGet("/programs", (int? from, int? count) =>
            Safe(async () => Results.Ok(await app.Engine.ReadProgramsAsync(from ?? 1, count ?? 20))));
        api.MapPost("/programs/{n:int}/recall", (int n, HttpContext ctx) =>
            Safe(async () => Results.Ok(await app.RecallAsync(n, Who(ctx)))));
        api.MapPost("/programs/{n:int}/save", (int n, SaveDto? dto, HttpContext ctx) =>
            Safe(async () => Results.Ok(await app.SaveAsync(n, dto?.Name, Who(ctx)))));

        api.MapGet("/steps", () => Safe(async () => Results.Ok(await app.Engine.ReadStepsAsync())));
        api.MapGet("/steps/{n:int}", (int n, int? sub) => Safe(async () => Results.Ok(await app.Engine.ReadStepAsync(n, sub))));
        api.MapPut("/steps/{n:int}", (int n, int? sub, Dictionary<string, JsonElement>? body, HttpContext ctx) =>
            Safe(async () => Results.Ok(await app.WriteStepAsync(n, sub, ToStrings(body), Who(ctx)))));
        api.MapDelete("/steps/{n:int}", (int n, int? sub, HttpContext ctx) =>
            Safe(async () => Results.Ok(await app.DeleteStepAsync(n, sub, Who(ctx)))));
        // แทรก / ต่อท้าย step: { mode, at? } (ไม่มี at = ต่อท้าย) — Manual เท่านั้น
        api.MapPost("/steps", (InsertDto? dto, HttpContext ctx) =>
            Safe(async () => Results.Ok(await app.InsertStepAsync(dto?.Mode, dto?.At, Who(ctx)))));
        // เปลี่ยนโหมดการเทสของ step หลัก: { mode } — Manual เท่านั้น
        api.MapPut("/steps/{n:int}/mode", (int n, ModeDto? dto, HttpContext ctx) =>
            Safe(async () => Results.Ok(await app.ChangeStepModeAsync(n, dto?.Mode, Who(ctx)))));
        api.MapGet("/steps/{n:int}/waves", (int n, int? sub) =>
            Safe(async () => Results.Ok(await app.Engine.ReadStepWavesAsync(n, sub))));

        api.MapPost("/hv/prepare", () => Results.Ok(new { token = app.PrepareToken(), expiresInSec = TesterEngine.TokenSeconds }));
        api.MapPost("/steps/{n:int}/sample", (int n, int? sub, TokenDto? dto, HttpContext ctx) => Safe(async () =>
        {
            await app.SampleAsync(n, sub, dto?.Token, Who(ctx));
            return Results.Ok(new { started = true });
        }));
        api.MapPost("/start", (StartDto? dto, HttpContext ctx) =>
            Safe(async () => Results.Ok(new { runId = await app.StartAsync(dto?.Sn, dto?.Token, Who(ctx)) })));
        // STOP ไม่ต้อง token / ได้ทุกโหมด (Func<...> ชัด ๆ ไม่ให้กลายเป็น RequestDelegate ที่ทิ้งคำตอบ)
        api.MapPost("/stop", (Func<HttpContext, Task<IResult>>)(ctx => Safe(async () =>
        {
            await app.StopAsync(Who(ctx));
            return Results.Ok(new { ok = true });
        })));

        api.MapPut("/mode", (ModeDto? dto, HttpContext ctx) => Safe(() =>
        {
            app.SetMode(dto?.Mode ?? "", Who(ctx));
            return Task.FromResult(Results.Ok(new { mode = app.Mode }));
        }));

        api.MapGet("/config/plc", () => Results.Json(app.Settings.Plc));
        api.MapPut("/config/plc", (PlcConfig? cfg, HttpContext ctx) => Safe(async () =>
        {
            if (cfg == null) throw new UserException("ไม่มีค่าตั้ง PLC");
            await app.SetPlcConfigAsync(cfg, Who(ctx));
            return Results.Ok(app.Settings.Plc);
        }));

        api.MapGet("/events", EventsAsync);
    }

    async Task EventsAsync(HttpContext ctx)
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        var (id, reader) = app.Hub.Subscribe();
        try
        {
            var first = JsonSerializer.Serialize(app.Status(), StationSettings.JsonCompact);
            await ctx.Response.WriteAsync($"event: status\ndata: {first}\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                using var keepAlive = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                keepAlive.CancelAfter(15000);
                try
                {
                    if (await reader.WaitToReadAsync(keepAlive.Token))
                    {
                        var sb = new StringBuilder();
                        while (reader.TryRead(out var msg)) sb.Append(msg);
                        await ctx.Response.WriteAsync(sb.ToString(), ctx.RequestAborted);
                    }
                    else break;
                }
                catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await ctx.Response.WriteAsync(": ping\n\n", ctx.RequestAborted);
                }
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
            // Dashboard ปิด
        }
        catch (IOException)
        {
            // หลุด
        }
        finally
        {
            app.Hub.Unsubscribe(id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Running = false;
        if (web == null) return;
        try
        {
            using var cts = new CancellationTokenSource(2000);
            await web.StopAsync(cts.Token);
        }
        catch
        {
            // ปิดโปรแกรมอยู่แล้ว
        }
        await web.DisposeAsync();
        web = null;
    }

    public sealed record SaveDto(string? Name);
    public sealed record TokenDto(string? Token);
    public sealed record StartDto(string? Token, string? Sn);
    public sealed record ModeDto(string? Mode);
    public sealed record InsertDto(string? Mode, int? At);
}
