using System.Text;

namespace IVRAgent.Voice.Brain;

// One thing the parser has seen in the reply call's JSON as it streams in
//   a finished top-level value: Key and Raw (the value's own JSON: "[...]", "true", "\"demo_booking\"", "null")
//   the start of the "say" string (SayStarted), and then its words as they are written (SayText)
public sealed record ReplyPiece(string? Key = null, string? Raw = null, string? SayText = null, bool SayStarted = false);

// The reply function's arguments arrive as small pieces of JSON ({"save":[{"field":"name","value":"Priya"}],"say":"Thanks, Pri ...).
// The caller must hear the words as they are written, and the code must know what the OTHER fields say BEFORE any word is
// spoken (so it can decide whether GPT's words are spoken at all). This reads the JSON as it streams: feed it each piece and
// it returns, in order, every top-level value that the piece completed, and the decoded text of "say" as it appears.
//
// It follows the JSON properly: only top-level keys count (a nested key or a value that merely contains the text "say" does
// not), and an escape, a \uXXXX or a value split between two pieces is held until it is whole.
public sealed class ReplyStreamParser
{
    private enum State { Start, ExpectKey, KeyString, AfterKey, BeforeValue, Capture, Say, AfterValue, Done }
    private enum Kind { String, Container, Literal }

    private State _state = State.Start;
    private readonly StringBuilder _key = new();
    private string _currentKey = "";
    private bool _escape;
    private string? _unicode;

    private readonly StringBuilder _raw = new();
    private Kind _kind;
    private int _depth;
    private bool _inString;

    // Whether the "say" string has started / ended
    public bool SayFound { get; private set; }
    public bool SayDone { get; private set; }

    public List<ReplyPiece> Feed(string piece)
    {
        var pieces = new List<ReplyPiece>();
        var text = new StringBuilder();

        void FlushText()
        {
            if (text.Length == 0)
                return;
            pieces.Add(new ReplyPiece(SayText: text.ToString()));
            text.Clear();
        }

        for (var i = 0; i < piece.Length; i++)
        {
            var c = piece[i];
            switch (_state)
            {
                case State.Start:
                    if (c == '{')
                        _state = State.ExpectKey;
                    break;

                case State.ExpectKey:
                    if (c == '"')
                    {
                        _key.Clear();
                        _escape = false;
                        _state = State.KeyString;
                    }
                    else if (c == '}')
                        _state = State.Done;
                    break;

                case State.KeyString:
                    if (_escape)
                    {
                        _key.Append(c);
                        _escape = false;
                    }
                    else if (c == '\\')
                        _escape = true;
                    else if (c == '"')
                    {
                        _currentKey = _key.ToString();
                        _state = State.AfterKey;
                    }
                    else
                        _key.Append(c);
                    break;

                case State.AfterKey:
                    if (c == ':')
                        _state = State.BeforeValue;
                    break;

                case State.BeforeValue:
                    if (char.IsWhiteSpace(c))
                        break;
                    if (_currentKey == "say" && c == '"')
                    {
                        SayFound = true;
                        _escape = false;
                        _unicode = null;
                        FlushText();
                        pieces.Add(new ReplyPiece(SayStarted: true));
                        _state = State.Say;
                        break;
                    }
                    _raw.Clear();
                    _raw.Append(c);
                    _depth = 0;
                    _inString = false;
                    _escape = false;
                    if (c == '"')
                    {
                        _kind = Kind.String;
                        _inString = true;
                    }
                    else if (c is '{' or '[')
                    {
                        _kind = Kind.Container;
                        _depth = 1;
                    }
                    else
                        _kind = Kind.Literal;
                    _state = State.Capture;
                    break;

                case State.Capture:
                    if (_kind == Kind.Literal)
                    {
                        if (c is ',' or '}' || char.IsWhiteSpace(c))
                        {
                            FlushText();
                            pieces.Add(new ReplyPiece(_currentKey, _raw.ToString()));
                            _state = State.AfterValue;
                            i--;   // this character belongs to what comes after the value
                        }
                        else
                            _raw.Append(c);
                        break;
                    }

                    _raw.Append(c);
                    if (_inString)
                    {
                        if (_escape)
                            _escape = false;
                        else if (c == '\\')
                            _escape = true;
                        else if (c == '"')
                        {
                            _inString = false;
                            if (_kind == Kind.String)
                            {
                                FlushText();
                                pieces.Add(new ReplyPiece(_currentKey, _raw.ToString()));
                                _state = State.AfterValue;
                            }
                        }
                    }
                    else if (c == '"')
                        _inString = true;
                    else if (c is '{' or '[')
                        _depth++;
                    else if (c is '}' or ']')
                    {
                        _depth--;
                        if (_depth == 0)
                        {
                            FlushText();
                            pieces.Add(new ReplyPiece(_currentKey, _raw.ToString()));
                            _state = State.AfterValue;
                        }
                    }
                    break;

                case State.Say:
                    if (_unicode is not null)
                    {
                        _unicode += c;
                        if (_unicode.Length == 4)
                        {
                            if (int.TryParse(_unicode, System.Globalization.NumberStyles.HexNumber, null, out var code))
                                text.Append((char)code);
                            _unicode = null;
                        }
                    }
                    else if (_escape)
                    {
                        _escape = false;
                        switch (c)
                        {
                            case 'n': text.Append('\n'); break;
                            case 't': text.Append(' '); break;
                            case 'r': case 'b': case 'f': break;
                            case 'u': _unicode = ""; break;
                            default: text.Append(c); break;   // \" \\ \/
                        }
                    }
                    else if (c == '\\')
                        _escape = true;
                    else if (c == '"')
                    {
                        SayDone = true;
                        _state = State.AfterValue;
                    }
                    else
                        text.Append(c);
                    break;

                case State.AfterValue:
                    if (c == ',')
                        _state = State.ExpectKey;
                    else if (c == '}')
                        _state = State.Done;
                    break;

                case State.Done:
                    FlushText();
                    return pieces;
            }
        }
        FlushText();
        return pieces;
    }
}
