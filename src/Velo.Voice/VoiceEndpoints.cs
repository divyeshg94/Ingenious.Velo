using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Velo.Agent;

namespace Velo.Voice;

public static class VoiceEndpoints
{
    public const string TwimlPath = "/api/voice/twiml";
    public const string RelayPath = "/api/voice/relay";

    /// <summary>Registers Velo On-Call services. Endpoints are only mapped when Voice:Enabled is true.</summary>
    public static IServiceCollection AddVeloVoice(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<VoiceOptions>(configuration.GetSection(VoiceOptions.SectionName));
        services.AddSingleton<IVoiceReplyGenerator, FoundryVoiceReplyGenerator>();
        return services;
    }

    public static bool IsVoiceEnabled(this IConfiguration configuration) =>
        configuration.GetSection(VoiceOptions.SectionName).GetValue<bool>(nameof(VoiceOptions.Enabled));

    public static IEndpointRouteBuilder MapVeloVoice(this IEndpointRouteBuilder app)
    {
        app.MapPost(TwimlPath, HandleIncomingCallAsync).AllowAnonymous().DisableAntiforgery();
        app.Map(RelayPath, HandleRelayAsync).AllowAnonymous();
        return app;
    }

    /// <summary>Twilio's voice webhook: validate the signature, then hand the call to ConversationRelay.</summary>
    internal static async Task<IResult> HandleIncomingCallAsync(
        HttpContext ctx, IOptions<VoiceOptions> options, ILoggerFactory loggerFactory)
    {
        var o = options.Value;
        var logger = loggerFactory.CreateLogger("Velo.Voice");

        if (!ctx.Request.HasFormContentType) return Results.BadRequest();
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var formParams = form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value.ToString()));

        var signedUrl = BuildPublicUrl(o.PublicBaseUrl, "https", TwimlPath, ctx.Request.QueryString.Value);
        if (!TwilioRequestValidator.IsValid(o.TwilioAuthToken, signedUrl, ctx.Request.Headers["X-Twilio-Signature"], formParams))
        {
            logger.LogWarning("VOICE: rejected a TwiML request with an invalid Twilio signature");
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var to = form["To"].ToString();
        var from = form["From"].ToString();
        var twiml = o.FindLine(to) is null && o.FindLine(from) is null
            ? TwiMLBuilder.SayAndHangUp(ConversationRelaySession.NotConfiguredMessage)
            : TwiMLBuilder.ConnectConversationRelay(
                BuildPublicUrl(o.PublicBaseUrl, "wss", RelayPath, null), o.WelcomeGreeting, o.TtsVoice);

        return Results.Content(twiml, "application/xml");
    }

    /// <summary>ConversationRelay WebSocket: validate the upgrade request, then run the call.</summary>
    internal static async Task HandleRelayAsync(HttpContext ctx)
    {
        var services = ctx.RequestServices;
        var o = services.GetRequiredService<IOptions<VoiceOptions>>().Value;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Velo.Voice");

        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Twilio signs the wss:// URL from the TwiML, with no form params.
        var signedUrl = BuildPublicUrl(o.PublicBaseUrl, "wss", RelayPath, ctx.Request.QueryString.Value);
        if (!TwilioRequestValidator.IsValid(o.TwilioAuthToken, signedUrl, ctx.Request.Headers["X-Twilio-Signature"]))
        {
            logger.LogWarning("VOICE: rejected a relay connection with an invalid Twilio signature");
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        var transport = new WebSocketRelayTransport(socket);
        var session = new ConversationRelaySession(
            transport,
            o,
            services.GetRequiredService<IVoiceReplyGenerator>(),
            services.GetRequiredService<IAgentDataProvider>(),
            services.GetRequiredService<IVoiceTenantScope>(),
            services.GetRequiredService<ILogger<ConversationRelaySession>>());

        await session.RunAsync(ctx.RequestAborted);
        await transport.CloseAsync(CancellationToken.None);
    }

    /// <summary>Rebuilds the public URL Twilio used, with the given scheme (https for webhooks, wss for the relay).</summary>
    internal static string BuildPublicUrl(string publicBaseUrl, string scheme, string path, string? query)
    {
        var baseUri = new Uri(publicBaseUrl.TrimEnd('/'));
        var builder = new UriBuilder(baseUri) { Scheme = scheme, Port = -1 };
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        builder.Path = basePath + path;
        builder.Query = string.IsNullOrEmpty(query) ? string.Empty : query.TrimStart('?');
        return builder.Uri.AbsoluteUri;
    }
}
