namespace IVRAgent.Application.Abstractions;

// A recording Twilio made, as downloaded: the WAV file, and how many channels were asked for and given (2: the caller and the other side apart; 1: Twilio only had them mixed)
public sealed record TwilioRecordingFile(byte[] Wav, int Channels);

// Twilio's recordings of our own account, by their id (RE…): download one, delete one. The link Twilio sends in a callback is never used, so the credentials only ever go
// to Twilio's own API address.
public interface ITwilioRecordings
{
    // The account and its credentials are set
    bool Ready { get; }

    // The recording as a WAV, two channels when Twilio has them; null while Twilio has not finished the file (404). Any other failure throws.
    Task<TwilioRecordingFile?> DownloadAsync(string recordingSid, string tag, CancellationToken ct);

    // Deletes Twilio's copy. True when it is gone (also when it already was); a failure throws.
    Task<bool> DeleteAsync(string recordingSid, string tag, CancellationToken ct);
}
