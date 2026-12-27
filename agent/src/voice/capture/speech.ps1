$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
$engine = New-Object System.Speech.Recognition.SpeechRecognitionEngine ([Globalization.CultureInfo]::GetCultureInfo('en-US'))
$grammar = New-Object System.Speech.Recognition.GrammarBuilder
$grammar.Culture = $engine.RecognizerInfo.Culture
$words = [System.Speech.Recognition.Choices]::new([string[]]@($env:VRCXD_WAKE, "Hey $env:VRCXD_WAKE", "Hi $env:VRCXD_WAKE"))
$grammar.Append($words)
$engine.LoadGrammar((New-Object System.Speech.Recognition.Grammar $grammar))
$command = New-Object System.Speech.Recognition.GrammarBuilder
$command.Culture = $grammar.Culture
$command.Append("Hey $env:VRCXD_WAKE")
$command.AppendDictation()
$engine.LoadGrammar((New-Object System.Speech.Recognition.Grammar $command))
# Let everyday speech compete with the keyword instead of forcing the closest match.
$engine.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo 16000, Sixteen, Mono
Add-Type -ReferencedAssemblies ([System.Speech.Recognition.SpeechRecognitionEngine].Assembly.Location) -TypeDefinition @"
using System;
using System.IO;
public sealed class PcmStream : Stream {
    public static void Listen(System.Speech.Recognition.SpeechRecognitionEngine engine) {
        engine.SpeechRecognized += (sender, e) => {
            var r = e.Result;
            if (r.Grammar == engine.Grammars[1] && r.Words.Count > 2) {
                var wake = r.Words[1];
                var audio = r.GetAudioForWordRange(r.Words[2], r.Words[r.Words.Count-1]);
                if (audio.Duration.TotalSeconds > 8) return;
                using (var pcm = new MemoryStream()) {
                    audio.WriteToAudioStream(pcm);
                    Console.WriteLine(Math.Min(wake.Confidence, r.Words[0].Confidence).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + Convert.ToBase64String(pcm.ToArray()));
                }
            }
            if (e.Result.Grammar == engine.Grammars[0])
                Console.WriteLine(e.Result.Confidence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        };
        engine.RecognizeCompleted += (sender, e) => Environment.Exit(1);
        engine.RecognizeAsync(System.Speech.Recognition.RecognizeMode.Multiple);
        Console.WriteLine("ready");
        System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
    }
    // Speech asks for Position on startup. The microphone stream only moves forward.
    readonly Stream input = Console.OpenStandardInput();
    long position;
    public override long Position { get { return position; } set { if(value != position) throw new NotSupportedException(); } }
    public override long Length { get { return long.MaxValue; } }
    public override bool CanSeek { get { return true; } }
    public override bool CanRead { get { return true; } }
    public override bool CanWrite { get { return false; } }
    public override int Read(byte[] b, int start, int count) {
        // A short read means end of audio to SAPI, even when more PCM is coming.
        int total = 0;
        while (total < count) {
            int n = input.Read(b, start + total, count - total);
            if (n == 0) Environment.Exit(0);
            total += n;
        }
        position += total;
        return total;
    }
    public override long Seek(long offset, SeekOrigin origin) {
        Position = origin == SeekOrigin.Current ? position + offset : offset;
        return position;
    }
    public override void Flush() {}
    public override void SetLength(long n) { throw new NotSupportedException(); }
    public override void Write(byte[] b, int start, int count) { throw new NotSupportedException(); }
}
"@
$engine.SetInputToAudioStream((New-Object PcmStream), $format)
$engine.EndSilenceTimeout = [TimeSpan]::FromMilliseconds(220)
[PcmStream]::Listen($engine)
