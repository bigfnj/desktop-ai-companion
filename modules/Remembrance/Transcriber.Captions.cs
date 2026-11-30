using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DesktopAICompanion.RemembranceModule
{
    internal static partial class Transcriber
    {
        internal delegate string GapRun(string wav, string exe, string model, CaptionInterval span, string outputBase, out bool ok, out string why);
        internal static GapRun WhisperGap = (string wav, string exe, string model, CaptionInterval span, string outputBase, out bool ok, out string why) =>
            RunWhisper(wav, exe, model, span, outputBase, out ok, out why);

        private static string GapLabel(CaptionInterval range) => CaptionLog.Stamp(range.Start) + " to " + CaptionLog.Stamp(range.End);
        // The mix ends on a sample boundary and capture can lag the stop clock. Ignore at most one second of end skew.
        private static readonly TimeSpan AudioEndTolerance = TimeSpan.FromSeconds(1);

        // A missing sidecar or one finalized with zero lines selects the ordinary WAV path.
        // An existing but unfinished or unreadable sidecar must not authorize replacing a named transcript.
        internal static string RebuildCaptionTranscript(string wav, string path, string exe, string model, string name,
            TimeSpan delay, TimeSpan stale, out bool saved)
        {
            saved = false;
            try
            {
                CaptionTranscript plan;
                DateTimeOffset? started;
                string title;
                try { plan = CaptionArchive.Read(Path.ChangeExtension(wav, CaptureStore.CaptionsSuffix), delay, stale, out started, out title); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                if (plan == null) return null;
                return TranscribeCaptions(plan, wav, path, exe, model, title ?? name, null, started, false, out saved, rebuilding: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException or ArgumentException or InvalidDataException)
            {
                return Header(name, null, null) + PendingBody("The saved captions are incomplete, changed or unreadable. Check the .captions.txt beside the WAV.", false);
            }
        }

        internal static string SaveCaptionBaseline(CaptionTranscript plan, string path, string name,
            IReadOnlyList<string> attendees, DateTimeOffset started)
        {
            string text = Header(name, attendees, started) + plan.Render((gap, before, after) =>
                "[Recording gap " + GapLabel(gap.Range) + "] Awaiting recording text.");
            return WriteCaptionTranscript(path, text) == null ? text : null;
        }

        internal static string TranscribeCaptions(CaptionTranscript plan, string wav, string path, string exe, string model,
            string name, IReadOnlyList<string> attendees, DateTimeOffset? started, bool exiting, out bool saved, string baseline = null, bool rebuilding = false)
        {
            string header = Header(name, attendees, started);
            var raw = new List<string>();
            bool keepEarlier = rebuilding && HoldsTranscript(path);
            bool earlierHasRecordingText = keepEarlier;
            if (keepEarlier)
            {
                string earlier = File.ReadAllText(path);
                int body = BodyStart(earlier);
                if (body >= 0 && earlier.AsSpan(body).StartsWith(CaptionTranscript.Source, StringComparison.Ordinal))
                {
                    earlierHasRecordingText = earlier.IndexOf("\n[Recording / Whisper ", body, StringComparison.Ordinal) >= 0;
                    // Keep the original meeting title, invited people and recording time. Refresh the transcription time.
                    string oldHeader = earlier.Substring(0, body);
                    int recordedLine = oldHeader.IndexOf('\n') + 1;
                    int transcribedLine = oldHeader.IndexOf('\n', recordedLine) + 1;
                    int lineEnd = oldHeader.IndexOfAny(new[] { '\r', '\n' }, transcribedLine);
                    if (lineEnd > transcribedLine && oldHeader.AsSpan(transcribedLine).StartsWith("Transcribed: ", StringComparison.Ordinal))
                        header = oldHeader.Substring(0, transcribedLine) + "Transcribed: " + DateTime.Now.ToString("f") + oldHeader.Substring(lineEnd);
                }
            }
            bool incomplete = false;
            bool recoveredWords = false;
            TimeSpan audioEnd = TryReadDuration(wav);
            string Note(CaptionInterval span, string reason) => "[Recording gap " + GapLabel(span) + "] " + reason;
            string Fill(CaptionGap candidate, string before, string after)
            {
                CaptionInterval gap = candidate.Range;
                if (exiting) return Note(gap, "The app closed before recording text could be added.");
                if (audioEnd > TimeSpan.Zero && gap.End > audioEnd && gap.End - audioEnd <= AudioEndTolerance)
                {
                    if (gap.Start >= audioEnd) return "";
                    gap = new CaptionInterval(gap.Start, audioEnd);
                }
                if (audioEnd <= gap.Start) { incomplete = true; return Note(gap, "No recorded audio was available."); }
                var lines = new List<string>();
                try
                {
                    var ranges = CaptionAudio.ActiveRanges(wav, gap);
                    if (ranges.Count == 0 && candidate.ObservedLoss) lines.Add(Note(new CaptionInterval(gap.Start, gap.End < audioEnd ? gap.End : audioEnd),
                        "No sustained audio activity detected."));
                    for (int i = 0; i < ranges.Count; i++)
                    {
                        CaptionInterval span = ranges[i];
                        if (!File.Exists(exe) || !File.Exists(model))
                        {
                            incomplete = true;
                            lines.Add(Note(span, "Whisper is not set up."));
                            continue;
                        }
                        string outputBase = WhisperOutputBase(wav) + ".gap-" + Guid.NewGuid().ToString("N");
                        raw.Add(outputBase + ".txt");
                        string body = WhisperGap(wav, exe, model, span, outputBase, out bool ok, out _);
                        if (!ok || string.IsNullOrWhiteSpace(body))
                        {
                            incomplete = true;
                            lines.Add(Note(span, ok ? "Whisper returned no words." : "Whisper could not transcribe this range."));
                            continue;
                        }
                        string kept = CaptionTranscript.TrimOverlap(body, i == 0 ? before : "", i + 1 == ranges.Count ? after : "");
                        if (!string.IsNullOrWhiteSpace(kept)) recoveredWords = true;
                        foreach (string line in kept.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            if (!string.IsNullOrWhiteSpace(line)) lines.Add("[Recording / Whisper " + GapLabel(span) + "] " + line.Trim());
                    }
                    if (gap.End > audioEnd)
                    {
                        incomplete = true;
                        lines.Add(Note(new CaptionInterval(audioEnd, gap.End), "No recorded audio was available."));
                    }
                }
                catch (InvalidDataException) { incomplete = true; lines.Add(Note(gap, "The recording format could not be read.")); }
                catch (IOException) { incomplete = true; lines.Add(Note(gap, "The recording could not be read.")); }
                catch (UnauthorizedAccessException) { incomplete = true; lines.Add(Note(gap, "The recording could not be read.")); }
                return string.Join(Environment.NewLine, lines);
            }

            // Save the named caption lines first. If Whisper or the app stops, the recording already has a transcript.
            string text = baseline ?? header + plan.Render((gap, before, after) => Note(gap.Range, exiting
                ? "The app closed before recording text could be added." : "Awaiting recording text."));
            string error = baseline == null && !keepEarlier ? WriteCaptionTranscript(path, text) : null;
            if (!exiting && (plan.Gaps.Count > 0 || keepEarlier))
            {
                text = header + plan.Render(Fill);
                bool preserve = keepEarlier && incomplete && (earlierHasRecordingText || !recoveredWords);
                error = preserve ? "some recording text could not be rebuilt; the earlier transcript is kept" : WriteCaptionTranscript(path, text);
            }
            saved = error == null;
            if (!saved)
                return header + PendingBody("The captions transcript could not be saved (" + error + "). " +
                    "Check the recording folder for the captions file and any .whisper.gap-*.txt recording text.", false);
            foreach (string file in raw)
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return text;
        }

        private static string WriteCaptionTranscript(string path, string text)
        {
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                File.WriteAllText(staging, text, new UTF8Encoding(false));
                File.Move(staging, path, true);
                return null;
            }
            catch (Exception ex) { return ex.GetType().Name; }
            finally { try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }
}
