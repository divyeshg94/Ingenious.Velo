using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Velo.Voice.OnCall;

namespace Velo.Voice;

public static class VoiceEndpoints
{
    public const string TwimlPath = "/api/voice/twiml";
    public const string RelayPath = "/api/voice/relay";
    public const string AuthorTwimlPath = "/api/voice/author-twiml";
    public const string AuthorConnectPath = "/api/voice/author-connect";
    public const string JudgePagePath = "/voice/try";

    internal const string AuthorNoKeyMessage = "No problem. Goodbye.";
    internal const string AuthorConnectingMessage = "Connecting you now.";
    internal const string AuthorUnknownCallMessage = "Sorry, this call has expired. Goodbye.";
    internal const string PublicLineBusyMessage =
        "Thanks for calling Velo On-Call. The demo line has taken all the calls it can today. Please try again tomorrow. Goodbye.";

    /// <summary>Registers Velo On-Call services. Endpoints are only mapped when Voice:Enabled is true.</summary>
    public static IServiceCollection AddVeloVoice(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<VoiceOptions>(configuration.GetSection(VoiceOptions.SectionName));
        services.AddSingleton<IVoiceReplyGenerator, FoundryVoiceReplyGenerator>();
        services.AddSingleton<IOnCallIncidentStore>(_ => new InMemoryOnCallIncidentStore(TimeProvider.System));
        services.AddSingleton<IPublicLineCallLimiter>(_ => new InMemoryPublicLineCallLimiter(TimeProvider.System));
        services.AddHttpClient<ITwilioCallPlacer, TwilioRestCallPlacer>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<IIncidentWorkItemCreator, AdoIncidentWorkItemCreator>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<IRollbackStarter, AdoRollbackStarter>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<IPullRequestAuthorLookup, AdoPullRequestAuthorLookup>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<IAuthorCaller, AuthorCaller>();
        services.AddSingleton<IFailedDeployCaller, FailedDeployCaller>();
        return services;
    }

    public static bool IsVoiceEnabled(this IConfiguration configuration) =>
        configuration.GetSection(VoiceOptions.SectionName).GetValue<bool>(nameof(VoiceOptions.Enabled));

    public static IEndpointRouteBuilder MapVeloVoice(this IEndpointRouteBuilder app)
    {
        app.MapPost(TwimlPath, HandleIncomingCallAsync).AllowAnonymous().DisableAntiforgery();
        app.Map(RelayPath, HandleRelayAsync).AllowAnonymous();
        app.MapPost(AuthorTwimlPath, HandleContributorCallAsync).AllowAnonymous().DisableAntiforgery();
        app.MapPost(AuthorConnectPath, HandleContributorConnectAsync).AllowAnonymous().DisableAntiforgery();
        app.MapGet(JudgePagePath, HandleJudgePage).AllowAnonymous();
        return app;
    }

    /// <summary>Twilio's voice webhook: validate the signature, then hand the call to ConversationRelay.</summary>
    internal static async Task<IResult> HandleIncomingCallAsync(
        HttpContext ctx, IOptions<VoiceOptions> options, IOnCallIncidentStore incidents,
        IPublicLineCallLimiter publicLines, ILoggerFactory loggerFactory)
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

        var resolution = o.ResolveLine(form["Direction"].ToString(), form["From"].ToString(), form["To"].ToString());
        if (resolution.Status == LineStatus.PinNotConfigured)
            logger.LogWarning("VOICE: a line without AllowAnyCaller has no PIN set; refusing its calls until one is configured");

        // A public demo line answers anyone, so it also has a daily cap. Calls Velo places itself aren't counted.
        var inbound = !form["Direction"].ToString().StartsWith("outbound", StringComparison.OrdinalIgnoreCase);
        if (resolution.Status == LineStatus.Allowed && inbound &&
            !publicLines.TryStartCall(resolution.Line!, form["CallSid"].ToString(), o.PublicLineMaxCallsPerDay))
        {
            logger.LogWarning("VOICE: the public demo line reached its daily call cap; turning the caller away");
            return Results.Content(TwiMLBuilder.SayAndHangUp(PublicLineBusyMessage), "application/xml");
        }
        var twiml = resolution.Status switch
        {
            LineStatus.Allowed => TwiMLBuilder.ConnectConversationRelay(
                BuildPublicUrl(o.PublicBaseUrl, "wss", RelayPath, null),
                Greeting(o, resolution.Line!, incidents.Find(form["CallSid"].ToString()) is not null),
                o.TtsVoice,
                keypadInput: resolution.Line!.RequiresPin,
                speech: o.Speech),
            LineStatus.CallerNotAllowed => TwiMLBuilder.SayAndHangUp(ConversationRelaySession.NotAuthorizedMessage),
            _ => TwiMLBuilder.SayAndHangUp(ConversationRelaySession.NotConfiguredMessage),
        };

        return Results.Content(twiml, "application/xml");
    }

    /// <summary>
    /// TwiML for a call Velo placed to a PR author: a short brief about their PR, then "press 1 to connect".
    /// Only calls Velo itself placed (known CallSid, same From and To) get anything but a goodbye.
    /// </summary>
    internal static async Task<IResult> HandleContributorCallAsync(
        HttpContext ctx, IOptions<VoiceOptions> options, IOnCallIncidentStore store, ILoggerFactory loggerFactory)
    {
        if (!ctx.Request.HasFormContentType) return Results.BadRequest();
        var o = options.Value;
        var (form, call) = await ReadContributorRequestAsync(ctx, o, AuthorTwimlPath, store, loggerFactory);
        if (form is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (call is null) return Xml(TwiMLBuilder.SayAndHangUp(AuthorUnknownCallMessage));

        return Xml(TwiMLBuilder.BriefAndGatherOneDigit(
            call.Brief, BuildPublicUrl(o.PublicBaseUrl, "https", AuthorConnectPath, null), AuthorNoKeyMessage));
    }

    /// <summary>The author's keypress: 1 rings the on-call engineer, anything else ends the call.</summary>
    internal static async Task<IResult> HandleContributorConnectAsync(
        HttpContext ctx, IOptions<VoiceOptions> options, IOnCallIncidentStore store, ILoggerFactory loggerFactory)
    {
        if (!ctx.Request.HasFormContentType) return Results.BadRequest();
        var o = options.Value;
        var (form, call) = await ReadContributorRequestAsync(ctx, o, AuthorConnectPath, store, loggerFactory);
        if (form is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (call is null) return Xml(TwiMLBuilder.SayAndHangUp(AuthorUnknownCallMessage));

        return form["Digits"].ToString() == "1"
            ? Xml(TwiMLBuilder.SayAndDial(AuthorConnectingMessage, call.LinePhoneNumber, call.OnCallNumber))
            : Xml(TwiMLBuilder.SayAndHangUp(AuthorNoKeyMessage));
    }

    /// <summary>Callers check the content type first, as <see cref="HandleIncomingCallAsync"/> does.</summary>
    /// <returns>The form (null when the signature is bad) and the author call it belongs to (null when unknown).</returns>
    private static async Task<(IFormCollection? Form, AuthorCall? Call)> ReadContributorRequestAsync(
        HttpContext ctx, VoiceOptions o, string path, IOnCallIncidentStore store, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("Velo.Voice");
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var formParams = form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value.ToString()));

        var signedUrl = BuildPublicUrl(o.PublicBaseUrl, "https", path, ctx.Request.QueryString.Value);
        if (!TwilioRequestValidator.IsValid(o.TwilioAuthToken, signedUrl, ctx.Request.Headers["X-Twilio-Signature"], formParams))
        {
            logger.LogWarning("VOICE: rejected an author-call request with an invalid Twilio signature");
            return (null, null);
        }

        var call = store.FindContributorCall(form["CallSid"].ToString());
        var matches = call is not null
            && VoiceOptions.NormalizePhone(form["From"].ToString()) == VoiceOptions.NormalizePhone(call.LinePhoneNumber)
            && VoiceOptions.NormalizePhone(form["To"].ToString()) == VoiceOptions.NormalizePhone(call.AuthorPhoneNumber);
        if (!matches) logger.LogWarning("VOICE: an author-call request didn't match a call Velo placed");
        return (form, matches ? call : null);
    }

    /// <summary>
    /// The judge test page. 404 unless Voice:JudgePage:PhoneNumber belongs to a line that allows any caller,
    /// so the page can never publish a number that guards real project data.
    /// </summary>
    internal static IResult HandleJudgePage(HttpContext ctx, IOptions<VoiceOptions> options)
    {
        var o = options.Value;
        if (JudgePage.FindPublicLine(o) is not { } line) return Results.NotFound();

        ctx.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        ctx.Response.Headers.CacheControl = "public, max-age=300";
        return Results.Content(JudgePage.Render(o, line), "text/html; charset=utf-8");
    }

    private static IResult Xml(string twiml) => Results.Content(twiml, "application/xml");

    private static string Greeting(VoiceOptions o, VoiceLine line, bool onCall)
    {
        if (!onCall) return line.RequiresPin ? o.PinGreeting : o.WelcomeGreeting;
        return line.RequiresPin
            ? $"{o.OnCallGreeting} {ConversationRelaySession.PinPromptMessage}"
            : o.OnCallGreeting;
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
            services.GetRequiredService<IVoiceContextLoader>(),
            services.GetRequiredService<IOnCallIncidentStore>(),
            services.GetRequiredService<IIncidentWorkItemCreator>(),
            services.GetRequiredService<IRollbackStarter>(),
            services.GetRequiredService<IAuthorCaller>(),
            services.GetRequiredService<ILogger<ConversationRelaySession>>());

        await session.RunAsync(ctx.RequestAborted);
        await transport.CloseAsync(CancellationToken.None);
    }

    /// <summary>Rebuilds the public URL Twilio used, with the given scheme (https for webhooks, wss for the relay).</summary>
    internal static string BuildPublicUrl(string publicBaseUrl, string scheme, string path, string? query)
    {
        var baseUri = new Uri(publicBaseUrl.TrimEnd('/'));
        // Keep an explicit non-default port (e.g. :8443); drop the scheme's default so https -> wss stays portless.
        var builder = new UriBuilder(baseUri) { Scheme = scheme, Port = baseUri.IsDefaultPort ? -1 : baseUri.Port };
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        builder.Path = basePath + path;
        builder.Query = string.IsNullOrEmpty(query) ? string.Empty : query.TrimStart('?');
        return builder.Uri.AbsoluteUri;
    }
}
