namespace IVRAgent.Infrastructure.External.Twilio;

// Bound from "Twilio". AccountSid and AuthToken are secrets (user-secrets); PhoneNumber may live in either.
public sealed class TwilioOptions
{
    public const string Section = "Twilio";

    public string? AccountSid { get; set; }
    public string? AuthToken { get; set; }

    // Our Twilio number in international format, e.g. +15550100000
    public string? PhoneNumber { get; set; }

    // Only Twilio may reach the webhooks: every request must carry a valid X-Twilio-Signature.
    // Set false only while debugging a signature mismatch.
    public bool ValidateSignature { get; set; } = true;

    // The web phone (wwwroot/phone.html, Twilio Voice JS SDK): the browser places calls through a TwiML App.
    // Secrets: an API key (SK… and its secret) signs the browser's access token; TwimlAppSid (AP…) is the
    // TwiML App whose Voice URL is <PublicUrl>/twiml/client.
    public string? ApiKeySid { get; set; }
    public string? ApiKeySecret { get; set; }
    public string? TwimlAppSid { get; set; }

    // true: a web-phone call dials PhoneNumber, so it reaches the agent as a real inbound call (/twiml/voice).
    // false: the web-phone call goes straight to the agent's answer, skipping the phone-network hop.
    public bool WebPhoneDialsNumber { get; set; } = true;

    // A web-phone call has no phone number of its own (it arrives from our own number). To try the "this number is on file" path from the
    // browser, put the number to pretend to call from here (as the database holds it). FOR TRYING ONLY: leave it empty in production, where
    // it would make every web-phone call look like that number. Real callers are never changed.
    public string? WebPhoneCallerNumber { get; set; }

    // The dev phone's "call as" list: who a web-phone call may pretend to come from, chosen on the page before the call. Only these ids
    // are accepted (a page cannot send any number it likes). FOR TRYING ONLY: set in appsettings.Development.json, empty in production,
    // where the choice is then ignored. A caller with an empty Number calls with no number at all.
    public List<WebPhoneCaller> WebPhoneCallers { get; set; } = [];

    public WebPhoneCaller? FindCaller(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : WebPhoneCallers.FirstOrDefault(c => string.Equals(c.Id?.Trim(), id.Trim(), StringComparison.OrdinalIgnoreCase));

    // What a call gets when it is answered: "agent" connects the audio stream to the voice agent;
    // "link-check" only speaks one sentence and hangs up (step 4: proves Twilio reaches us, costs no Deepgram or OpenAI)
    public string AnswerWith { get; set; } = "agent";

    public bool LinkCheckOnly => string.Equals(AnswerWith?.Trim(), "link-check", StringComparison.OrdinalIgnoreCase);

    public bool WebPhoneConfigured =>
        !string.IsNullOrWhiteSpace(ApiKeySid) && !string.IsNullOrWhiteSpace(ApiKeySecret) && !string.IsNullOrWhiteSpace(TwimlAppSid);

    // Names of the web-phone secrets that are not set
    public IReadOnlyList<string> WebPhoneMissing() =>
        new (string Name, string? Value)[]
        {
            ("Twilio:AccountSid", AccountSid), ("Twilio:ApiKeySid", ApiKeySid),
            ("Twilio:ApiKeySecret", ApiKeySecret), ("Twilio:TwimlAppSid", TwimlAppSid),
        }.Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Name).ToList();
}

// One entry of Twilio:WebPhoneCallers: { "id": "northwind", "label": "Northwind Mechanical (number on file)", "number": "+15550107001" }
public sealed class WebPhoneCaller
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Number { get; set; }
}

// The webhook addresses Twilio needs, built from PublicUrl (the tunnel, e.g. https://name.ngrok-free.dev).
// Twilio signs the exact URL it calls, so the address in the Twilio console must be exactly these.
public sealed record TwilioLinks(string? PublicUrl, string? Problem)
{
    public const string VoicePath = "/twiml/voice";
    public const string StatusPath = "/twilio/status";
    public const string ClientPath = "/twiml/client";              // the TwiML App's Voice URL (web phone)
    public const string DialResultPath = "/twiml/client/dial-result";
    public const string StreamPath = "/ws/twilio";                 // Twilio's audio WebSocket (<Connect><Stream>)
    public const string AfterStreamPath = "/twiml/after-stream";   // what Twilio asks for when our side closes the audio stream (<Redirect>): hang up, or ring a person
    public const string TransferResultPath = "/twiml/transfer-result";   // how the ring to a person ended (<Dial action>)
    public const string RecordingStatusPath = "/twiml/recording-status"; // Twilio's recording of the whole call is ready, or was empty (<Recording recordingStatusCallback>)

    public bool Ok => Problem is null;
    public string? RecordingStatusUrl => Ok ? PublicUrl + RecordingStatusPath : null;
    public string? AfterStreamUrl => Ok ? PublicUrl + AfterStreamPath : null;
    public string? TransferResultUrl => Ok ? PublicUrl + TransferResultPath : null;
    public string? VoiceUrl => Ok ? PublicUrl + VoicePath : null;
    public string? StatusUrl => Ok ? PublicUrl + StatusPath : null;
    public string? ClientUrl => Ok ? PublicUrl + ClientPath : null;
    public string? StreamUrl => Ok ? "wss://" + new Uri(PublicUrl!).Host + StreamPath : null;

    public static TwilioLinks From(string? publicUrl)
    {
        if (string.IsNullOrWhiteSpace(publicUrl))
            return new(null, "PublicUrl is not set: put the tunnel address (https://….ngrok-free.dev) in appsettings.json");
        if (!Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return new(publicUrl, $"PublicUrl \"{publicUrl}\" must be an https address, e.g. https://name.ngrok-free.dev");
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0)
            return new(publicUrl, $"PublicUrl \"{publicUrl}\" must be only the address, with no path");
        return new(uri.GetLeftPart(UriPartial.Authority), null);
    }
}
