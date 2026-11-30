using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DesktopAICompanion.RemembranceModule.CaptionReader;
using NAudio.Wave;

namespace DesktopAICompanion.RemembranceModule
{
    internal static class CaptionTranscriptSelfCheck
    {
        private static TimeSpan S(int seconds) => TimeSpan.FromSeconds(seconds);
        private static void Say(CaptionLog log, int at, string key, string name, string words) =>
            log.Apply(CaptionRead.Showing(new[] { new CaptionLine(key, name, words) }, "fixture"), S(at), true);

        private static CaptionTranscript Finish(CaptionLog log, int end)
        {
            log.End(S(end));
            return CaptionTranscript.From(log, S(end), S(2), S(15));
        }

        private static void MakeWave(string name, bool silent)
        {
            using var file = new WaveFileWriter(name, new WaveFormat(16000, 16, 1));
            for (int second = 0; second < 28; second++)
            {
                short level = silent ? (short)0 : (short)(1000 + second);
                var sample = new byte[32000];
                for (int i = 0; i < sample.Length; i += 2)
                {
                    sample[i] = (byte)level;
                    sample[i + 1] = (byte)(level >> 8);
                }
                file.Write(sample, 0, sample.Length);
            }
        }

        internal static void Run(Action<string, bool> check, string scratch)
        {
            Directory.CreateDirectory(scratch);
            string wav = Path.Combine(scratch, "caption-mix.wav");
            string silent = Path.Combine(scratch, "caption-silence.wav");
            string path = Path.Combine(scratch, "caption-mix.transcript.txt");
            MakeWave(wav, false);
            MakeWave(silent, true);
            CheckActivity(check, scratch);
            Transcriber.GapRun savedGap = Transcriber.WhisperGap;
            var spans = new List<CaptionInterval>();
            var samples = new List<short>();
            var durations = new List<TimeSpan>();
            string reply = "recording words";
            TimeSpan? refuseGapAt = null;
            try
            {
                Transcriber.WhisperGap = (string file, string exe, string model, CaptionInterval span, string output, out bool ok, out string why) =>
                {
                    spans.Add(span);
                    if (span.Start == refuseGapAt) { ok = false; why = "synthetic refusal"; return ""; }
                    using var bytes = new MemoryStream();
                    CaptionAudio.WriteWave(bytes, file, span);
                    bytes.Position = 0;
                    using var input = new WaveFileReader(bytes);
                    durations.Add(input.TotalTime);
                    var first = new byte[2];
                    input.ReadExactly(first);
                    samples.Add(BitConverter.ToInt16(first));
                    File.WriteAllText(output + ".txt", reply);
                    ok = true;
                    why = "";
                    return reply;
                };
                string Save(CaptionTranscript plan, string audio, string destination = null)
                {
                    string value = Transcriber.TranscribeCaptions(plan, audio, destination ?? path, wav, wav,
                        "Synthetic", null, DateTimeOffset.UnixEpoch, false, out bool saved);
                    return saved && File.ReadAllText(destination ?? path) == value ? value : "";
                }

                var complete = new CaptionLog();
                Say(complete, 1, "a", "Avery", "draft phrase");
                Say(complete, 3, "a", "Avery", "corrected phrase");
                string full = Save(Finish(complete, 7), wav);
                check("captions transcript: full caption coverage saves the latest speaker line once and makes zero Whisper calls",
                    spans.Count == 0 && full.Contains("Avery: corrected phrase") && !full.Contains("draft phrase") &&
                    full.IndexOf("Avery:", StringComparison.Ordinal) == full.LastIndexOf("Avery:", StringComparison.Ordinal));

                var late = new CaptionLog();
                Say(late, 8, "a", "Avery", "captions began");
                var latePlan = Finish(late, 12);
                string lateText = Save(latePlan, wav);
                check("captions transcript: a late first caption fills only the audio before its delay-adjusted start",
                    spans.SequenceEqual(new[] { new CaptionInterval(S(0), S(6)) }) && durations.Single() == S(6) &&
                    samples.Single() == 1000 && lateText.Contains("[Recording / Whisper 00:00:00 to 00:00:06] recording words") &&
                    lateText.IndexOf("recording words", StringComparison.Ordinal) < lateText.IndexOf("Avery: captions began", StringComparison.Ordinal));

                var closed = new CaptionLog();
                Say(closed, 1, "a", "Avery", "we agreed today");
                closed.Apply(CaptionRead.NoneShowing(), S(4), true);
                closed.Apply(CaptionRead.NoneShowing(), S(5), true);
                Say(closed, 9, "b", "Blake", "next steps here");
                var middle = Finish(closed, 13);
                reply = "agreed today new content\nsecond line next steps";
                string mixed = Save(middle, wav);
                check("captions transcript: a closed pane fills only its audio samples, labels each Whisper line and removes overlap at both joins",
                    spans.Count == 2 && spans[1] == new CaptionInterval(S(2), S(7)) && durations[1] == S(5) && samples[1] == 1002 &&
                    mixed.Contains("Avery: we agreed today" + Environment.NewLine + "[Recording / Whisper 00:00:02 to 00:00:07] new content" +
                        Environment.NewLine + "[Recording / Whisper 00:00:02 to 00:00:07] second line" + Environment.NewLine + "Blake: next steps here"));
                string quiet = Save(middle, silent);
                string missing = Save(middle, null);
                check("captions transcript: silence and missing audio each preserve captions and report a distinct gap without calling Whisper",
                    spans.Count == 2 && quiet.Contains("No sustained audio activity detected.") && missing.Contains("No recorded audio was available.") &&
                    quiet.Contains("Blake: next steps here") && missing.Contains("Blake: next steps here"));

                var frozen = new CaptionLog();
                Say(frozen, 1, "same", "Avery", "one line");
                Say(frozen, 22, "same", "Avery", "one line");
                reply = "later speech";
                string stale = Save(Finish(frozen, 25), wav);
                check("captions transcript: audio continuing under an unchanged caption buffer fills the stale interval",
                    spans.Count == 3 && spans[2] == new CaptionInterval(S(16), S(25)) && samples[2] == 1016 &&
                    stale.Contains("[Recording / Whisper 00:00:16 to 00:00:25] later speech"));

                var none = new CaptionLog();
                none.Apply(CaptionRead.NoneShowing(), S(1), true);
                var other = new CaptionLog();
                other.Apply(CaptionRead.NoClient(), S(1), false);
                check("captions transcript: no usable Teams lines and a non-Teams recording both select the existing recorder-only path",
                    Finish(none, 5) == null && Finish(other, 5) == null && CaptionTranscript.From(null, S(5), S(2), S(15)) == null);
                check("captions transcript: successful gap fills leave no intermediate Whisper text",
                    !Directory.EnumerateFiles(scratch, "*.whisper.gap-*.txt").Any());
                string sidecar = Path.ChangeExtension(wav, CaptureStore.CaptionsSuffix);
                var corrected = new CaptionLog();
                Say(corrected, 1, "a", "Desk: Avery", "draft");
                Say(corrected, 5, "a", "Desk: Avery", "corrected");
                corrected.End(S(25));
                string archive = corrected.Render("Synthetic", DateTimeOffset.UnixEpoch, S(25));
                File.WriteAllText(sidecar, archive);
                int calls = spans.Count;
                string rebuilt = Transcriber.RebuildCaptionTranscript(wav, path, wav, wav, "Synthetic", S(2), S(15), out bool rebuiltOk);
                check("captions transcript: manual readback preserves a colon in the speaker name and uses the last correction time",
                    rebuiltOk && rebuilt == File.ReadAllText(path) && rebuilt.Contains("Desk: Avery: corrected") &&
                    spans.Count == calls + 1 && spans[^1] == new CaptionInterval(S(20), S(25)));
                string originalText = File.ReadAllText(path);
                File.WriteAllText(sidecar, archive.Replace("Desk: Avery: corrected", "Desk: Blake: corrupted"));
                string badArchive = Transcriber.RebuildCaptionTranscript(wav, path, wav, wav, "Synthetic", S(2), S(15), out bool replaced);
                check("captions transcript: a changed captions file preserves the previous named transcript and reports failure",
                    !replaced && Transcriber.IsPendingStub(badArchive) && File.ReadAllText(path) == originalText && spans.Count == calls + 1);
                File.WriteAllText(sidecar, archive);
                string missingModel = Transcriber.RebuildCaptionTranscript(wav, path, wav, null, "Synthetic", S(2), S(15), out replaced);
                check("captions transcript: a manual retry that cannot fill a range keeps the existing transcript",
                    !replaced && Transcriber.IsPendingStub(missingModel) && File.ReadAllText(path) == originalText);
                string legacy = closed.Render("Earlier format", DateTimeOffset.UnixEpoch, S(13));
                int indexAt = legacy.LastIndexOf("Recording timing index v1: ", StringComparison.Ordinal);
                File.WriteAllText(sidecar, legacy.Substring(0, indexAt).Replace(CaptionArchive.IndexNotice, ""));
                var earlier = CaptionArchive.Read(sidecar, S(2), S(15), out _, out _);
                check("captions transcript: a finalized earlier-format captions file rebuilds its named lines and known gap",
                    earlier.Lines.Count == 2 && earlier.Lines[0].Speaker == "Avery" && earlier.Lines[1].Text == "next steps here" &&
                    earlier.Gaps.Select(gap => gap.Range).SequenceEqual(new[] { new CaptionInterval(S(2), S(7)) }));
                var partial = new CaptionLog();
                Say(partial, 1, "a", "Avery", "first line");
                partial.Apply(CaptionRead.NoneShowing(), S(4), true);
                partial.Apply(CaptionRead.NoneShowing(), S(5), true);
                Say(partial, 10, "b", "Blake", "next line");
                Say(partial, 15, "c", "Casey", "last line");
                var plan = Finish(partial, 40);
                Transcriber.SaveCaptionBaseline(plan, path, "Standup", new[] { "Fixture invitee" }, DateTimeOffset.UnixEpoch);
                File.WriteAllText(sidecar, partial.Render("Standup", DateTimeOffset.UnixEpoch, S(40)));
                reply = "recovered early gap";
                string partialRetry = Transcriber.RebuildCaptionTranscript(wav, path, wav, wav, "recording", S(2), S(15), out rebuiltOk);
                check("captions transcript: manual retry adds recovered text to a pending transcript when later audio is missing and keeps its meeting header",
                    rebuiltOk && partialRetry.StartsWith("Standup" + Environment.NewLine, StringComparison.Ordinal) &&
                    partialRetry.Contains("Invited (1): Fixture invitee") && partialRetry.Contains("recovered early gap") &&
                    partialRetry.Contains("No recorded audio was available.") && partialRetry.Contains("Casey: last line"));
                string blocked = Path.Combine(scratch, "directory-in-place-of-transcript");
                Directory.CreateDirectory(blocked);
                string failure = Transcriber.TranscribeCaptions(middle, wav, blocked, wav, wav, "Synthetic", null,
                    DateTimeOffset.UnixEpoch, false, out bool written);
                check("captions transcript: failed final save keeps the recovered gap text and reports failure",
                    !written && Transcriber.IsPendingStub(failure) &&
                    Directory.EnumerateFiles(scratch, "*.whisper.gap-*.txt").Any(file => File.ReadAllText(file) == reply));
                foreach (TimeSpan difference in new[] { TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(500) })
                {
                    var laggingClock = new CaptionLog();
                    Say(laggingClock, 6, "a", "Avery", "named line");
                    TimeSpan stop = S(28) + difference;
                    laggingClock.End(stop);
                    var tailPlan = CaptionTranscript.From(laggingClock, stop, S(2), S(15));
                    File.WriteAllText(sidecar, laggingClock.Render("Tail fixture", DateTimeOffset.UnixEpoch, stop));
                    refuseGapAt = TimeSpan.Zero;
                    reply = "earlier recording text";
                    string firstRun = Save(tailPlan, wav);
                    refuseGapAt = null;
                    reply = "successful retry";
                    string retry = Transcriber.RebuildCaptionTranscript(wav, path, wav, wav, "Tail fixture", S(2), S(15), out bool done);
                    check("captions transcript: a " + difference.Ticks + "-tick clock overrun creates no missing-audio note and permits a successful manual retry",
                        firstRun.Contains("could not transcribe this range") && firstRun.Contains("earlier recording text") &&
                        !firstRun.Contains("No recorded audio was available") && done && File.ReadAllText(path) == retry &&
                        retry.Contains("successful retry") && !retry.Contains("could not transcribe") && !retry.Contains("No recorded audio was available"));
                }
                var switchedOff = new CaptionLog();
                Say(switchedOff, 6, "a", "Avery", "before turning off");
                switchedOff.TurnOff(S(7));
                switchedOff.TurnOn(S(12));
                Say(switchedOff, 12, "b", "Blake", "after resuming");
                reply = "turning off remaining speech";
                string offText = Save(Finish(switchedOff, 14), wav);
                check("captions transcript: switching captions off includes speech awaiting display before the switch",
                    spans[^1] == new CaptionInterval(S(5), S(10)) &&
                    offText.Contains("Avery: before turning off" + Environment.NewLine +
                        "[Recording / Whisper 00:00:05 to 00:00:10] remaining speech" + Environment.NewLine + "Blake: after resuming"));
                var outsideTolerance = new CaptionLog();
                Say(outsideTolerance, 1, "a", "Avery", "last caption");
                var beyond = S(29) + TimeSpan.FromTicks(1);
                outsideTolerance.End(beyond);
                string shortAudio = Save(CaptionTranscript.From(outsideTolerance, beyond, S(2), S(15)), wav);
                check("captions transcript: missing audio beyond one second is reported",
                    shortAudio.Contains("[Recording gap 00:00:28 to 00:00:29] No recorded audio was available."));
                string silentStale = Save(Finish(frozen, 25), silent);
                check("captions transcript: an unchanged caption during silence leaves only the named line in the transcript",
                    silentStale.EndsWith("Avery: one line" + Environment.NewLine, StringComparison.Ordinal));
                var overlapping = new CaptionLog();
                Say(overlapping, 1, "a", "Avery", "one line");
                overlapping.Apply(CaptionRead.NoneShowing(), S(18), true);
                overlapping.Apply(CaptionRead.NoneShowing(), S(19), true);
                string confirmed = Save(Finish(overlapping, 25), silent);
                check("captions transcript: a silent stale interval merging with a confirmed loss still reports the observed gap",
                    confirmed.Contains("No sustained audio activity detected."));
            }
            finally { Transcriber.WhisperGap = savedGap; }
            CheckBinaryInput(check, scratch, wav);
        }

        private static void CheckActivity(Action<string, bool> check, string scratch)
        {
            string path = Path.Combine(scratch, "audio activity islands.wav");
            var loud = new byte[3200];
            var quiet = new byte[loud.Length];
            for (int i = 0; i < loud.Length; i += 2) { loud[i] = 0xe8; loud[i + 1] = 3; }
            using (var file = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
            {
                for (int frame = 0; frame < 120; frame++)
                {
                    bool active = frame is 1 or 2 or 12 or 13 or 44 or 45 or 74 or 84 or 110 or 111;
                    file.Write(active ? loud : quiet, 0, loud.Length);
                }
            }
            var ranges = CaptionAudio.ActiveRanges(path, new CaptionInterval(S(1), S(10)));
            check("captions transcript: signal detection separates two audible stretches and skips isolated clicks and out-of-range speech",
                ranges.SequenceEqual(new[] {
                    new CaptionInterval(S(1), TimeSpan.FromMilliseconds(1600)),
                    new CaptionInterval(TimeSpan.FromMilliseconds(4200), TimeSpan.FromMilliseconds(4800))
                }));
        }

        private static void CheckBinaryInput(Action<string, bool> check, string scratch, string wav)
        {
            var originalStart = Transcriber.StartChild;
            var originalJob = Transcriber.AttachJob;
            string prefix = Path.Combine(scratch, "pipe output");
            string copy = Path.Combine(scratch, "what the child received.wav");
            bool arguments = false;
            try
            {
                Transcriber.StartChild = psi =>
                {
                    arguments = psi.RedirectStandardInput && psi.ArgumentList.SequenceEqual(
                        new[] { "-m", wav, "-f", "-", "-otxt", "-of", prefix });
                    psi.FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    psi.Environment["CAPTION_TEST_WAVE"] = copy;
                    psi.Environment["CAPTION_TEST_TEXT"] = prefix + ".txt";
                    psi.ArgumentList.Clear();
                    psi.ArgumentList.Add("-NoProfile");
                    psi.ArgumentList.Add("-NonInteractive");
                    psi.ArgumentList.Add("-Command");
                    psi.ArgumentList.Add("$ErrorActionPreference='Stop'; $sink=[IO.File]::Create($env:CAPTION_TEST_WAVE); " +
                        "try { [Console]::OpenStandardInput().CopyTo($sink) } finally { $sink.Dispose() }; " +
                        "[IO.File]::WriteAllText($env:CAPTION_TEST_TEXT,'synthetic pipe answer')");
                    return Process.Start(psi);
                };
                Transcriber.AttachJob = process => new MemoryStream();
                string result = Transcriber.WhisperGap(wav, wav, wav, new CaptionInterval(S(4), S(7)), prefix, out bool ok, out _);
                byte[] received = File.Exists(copy) ? File.ReadAllBytes(copy) : Array.Empty<byte>();
                check("captions transcript: a real child receives exactly the selected PCM samples and returns its gap text",
                    arguments && ok && result == "synthetic pipe answer" && received.Length == 44 + 3 * 32000 &&
                    System.Text.Encoding.ASCII.GetString(received, 0, 4) == "RIFF" &&
                    BitConverter.ToInt32(received, 40) == 3 * 32000 && BitConverter.ToInt16(received, 44) == 1004 &&
                    BitConverter.ToInt16(received, received.Length - 2) == 1006);
            }
            finally
            {
                Transcriber.StartChild = originalStart;
                Transcriber.AttachJob = originalJob;
            }
        }
    }
}
