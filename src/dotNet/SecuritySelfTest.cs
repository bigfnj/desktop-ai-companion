using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using DesktopAICompanion.ModuleKit;   // CrossSessionLock (F358)
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Xml;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAICompanion
{
    /// <summary>Dependency-free security regression checks run by CI and release packaging.</summary>
    internal static partial class SecuritySelfTest
    {
        /// <summary>
        /// A structurally valid MPEG audio clip (frame sync, a few near-silent frames), shared with
        /// --audio-selftest so the ACM decode branch has an input that is really an MP3 (F246). Fresh bytes
        /// per call as hygiene, not as a dependency (RA-260): neither consumer (the static DecodeModuleAudio,
        /// AddSound) can reach AudioOutput's per-instance decode cache, so no cache couples two tests today;
        /// a copy per call keeps that true if one of them ever caches by array identity.
        /// </summary>
        internal static byte[] ValidMp3Fixture()
        {
            return Convert.FromBase64String(
                "/+MYxAAAAANIAAAAAExBTUUzLjEwMFVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
                "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV/+MYxDsAAANIAAAAAFVVVVVVVVVVVVVV" +
                "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
                "/+MYxHYAAANIAAAAAFVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
                "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV/+MYxLEAAANIAAAAAFVVVVVVVVVVVVVV" +
                "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV");
        }

        public static bool Run(TextWriter output)
        {
            output = output ?? TextWriter.Null;
            int failures = 0;
            string defaultXml = Properties.Resources.animations;

            // Every section runs under Section(), so one that throws is a named [FAIL] line and the sections
            // after it still run. Until 2026-09-30 Run had no catch at all: an exception a section did not
            // expect (the four download-deadline sections catch only TimeoutException) escaped Main as an
            // unhandled exception, so the process died with a stack dump, every later check was skipped and
            // the summary below never printed. The exit code still failed the gate; the report said nothing
            // about why (F298).
            Section("CheckCrossSessionLock", CheckCrossSessionLock, ref failures, output);
            Section("core checks",
                delegate(ref int f, TextWriter o) { CoreChecks(defaultXml, ref f, o); },
                ref failures, output);
            Section("CheckRetainedLocalXmlAdmission", CheckRetainedLocalXmlAdmission, ref failures, output);
            Section("CheckIconDirectoryPreflight",
                delegate(ref int f, TextWriter o) { CheckIconDirectoryPreflight(defaultXml, ref f, o); },
                ref failures, output);
            Section("CheckPetXmlResourceLimits",
                delegate(ref int f, TextWriter o) { CheckPetXmlResourceLimits(defaultXml, ref f, o); },
                ref failures, output);
            Section("CheckAnimationReachability",
                delegate(ref int f, TextWriter o) { CheckAnimationReachability(defaultXml, ref f, o); },
                ref failures, output);
            Section("CheckAudioValidation",
                delegate(ref int f, TextWriter o) { CheckAudioValidation(defaultXml, ref f, o); },
                ref failures, output);
            Section("CheckAboutLinkPolicy", CheckAboutLinkPolicy, ref failures, output);
            Section("CheckShimejiExtensionGate",
                delegate(ref int f, TextWriter o) { CheckShimejiExtensionGate(defaultXml, ref f, o); },
                ref failures, output);
            Section("CheckSharedSpriteFrameOwnership", CheckSharedSpriteFrameOwnership, ref failures, output);
            // The smart-fortune lifecycle checks moved to the Fortunes module with the engine (S3d) and run
            // under --fortunes-engine-selftest; the idle-schedule check that stood beside them went with
            // GenerationAwareIdleSchedule on 2026-09-27, and its dispose-counting double (DiagnosticOwnedValue)
            // followed on 2026-09-30 (F302).
            Section("CheckSecureDownloadDeadline", CheckSecureDownloadDeadline, ref failures, output);
            Section("CheckSecureDownloadReliability", CheckSecureDownloadReliability, ref failures, output);
            Section("CheckRestartLifecycle", CheckRestartLifecycle, ref failures, output);

            output.WriteLine(failures == 0
                ? "Security self-test: PASS"
                : "Security self-test: FAIL (" + failures + " checks)");
            return failures == 0;
        }

        private delegate void SectionBody(ref int failures, TextWriter output);

        /// <summary>Run one section; an exception it did not expect becomes a [FAIL] line naming the section
        /// (type and message, no stack: the gate runs the Release build with no symbols, so a trace would carry
        /// no line numbers) and the remaining sections still run (F298).</summary>
        private static void Section(string name, SectionBody body, ref int failures, TextWriter output)
        {
            try
            {
                body(ref failures, output);
            }
            catch (Exception ex)
            {
                Check(false, name + " threw " + ex.GetType().Name + ": " + ex.Message, ref failures, output);
            }
        }

        /// <summary>The checks Run carried inline before every section was guarded: catalog ids, expressions,
        /// pet XML admission, and the DTD and zero-tile rejections.</summary>
        private static void CoreChecks(string defaultXml, ref int failures, TextWriter output)
        {
            Check(SecureDownload.IsSafeId("dadjokes"), "safe catalog id", ref failures, output);
            Check(!SecureDownload.IsSafeId("../escape"), "path traversal id rejected", ref failures, output);
            Check(!SecureDownload.IsSafeId("CON"), "Windows device id rejected", ref failures, output);
            // Two checks on the commit-pinned URL validator stood here. Production never pinned to a commit
            // (every catalog URL is branch-pinned, integrity anchored by SHA-256), and the branch validator's
            // rejections are asserted where it is consumed, by RemoteCatalog.SelfTest's bad-host case (F296).

            CheckExpression("1+2*3", 7, ref failures, output);
            CheckExpression("Convert(101/2,System.Int32)%30", 20, ref failures, output);
            CheckExpression("(screenW-imageW)/2", 40, ref failures, output);
            string expressionError;
            Check(!SafeExpression.IsValid("IIF(1=1,1,0)", out expressionError),
                "DataTable expression functions rejected", ref failures, output);
            Check(!SafeExpression.IsValid("1/0", out expressionError),
                "division by zero rejected", ref failures, output);
            Check(SafeExpression.IsValid("1/(screenW-17)", out expressionError),
                "variable-dependent divisor is syntax-valid independent of screen state",
                ref failures, output);
            Check(SafeExpression.IsValid("1/(screenW-3440)", out expressionError),
                "runtime-zero divisor is not fabricated during validation",
                ref failures, output);
            Check(!SafeExpression.IsValid("missingVariable+1", out expressionError),
                "unknown expression variable rejected", ref failures, output);
            Check(!SafeExpression.IsValid("2147483648", out expressionError),
                "known constant result overflow rejected", ref failures, output);
            Check(Throws<DivideByZeroException>(delegate
                {
                    SafeExpression.Evaluate(
                        "1/(screenW-3440)",
                        delegate(string name)
                        {
                            if (name == "screenW") return 3440.0;
                            return 17.0;
                        });
                }),
                "runtime expression still rejects the actual zero divisor",
                ref failures, output);

            XmlData.RootNode parsed;
            string xmlError;
            Check(CompanionXmlValidator.TryParse(defaultXml, out parsed, out xmlError),
                "bundled pet XML validates" + FormatError(xmlError), ref failures, output);
            string canonicalPetPath;
            string petPathError;
            // The REASON, not just the boolean. "Rejected before probing" is the property that matters
            // here (a UNC path handed to CreateFile is an SMB/NTLM round trip to the attacker's host),
            // and every rejection path returns false -- including one that opened the share first and
            // failed because the host does not resolve. The pre-open rejection in CanonicalizeLocalPath
            // has its own message; the post-open ones read differently ("Could not open the local pet
            // XML.", "...existing reparse-free file on a local drive."), so EXACT equality is what tells
            // them apart (F299). Asserted on both inputs, each with its own line, so the report names
            // which shape regressed.
            const string rejectedBeforeProbing = "The local pet must be an absolute path on a local drive.";
            bool uncRejected = !CompanionXmlValidator.TryResolveLocalXmlFile(
                @"\\attacker.invalid\share\pet.xml", out canonicalPetPath, out petPathError);
            Check(
                uncRejected && petPathError == rejectedBeforeProbing,
                "UNC pet XML path rejected before probing" +
                    (uncRejected ? " (reason: " + petPathError + ")" : " -- it was ACCEPTED"),
                ref failures,
                output);
            bool deviceRejected = !CompanionXmlValidator.TryResolveLocalXmlFile(
                @"\\?\UNC\attacker.invalid\share\pet.xml", out canonicalPetPath, out petPathError);
            Check(
                deviceRejected && petPathError == rejectedBeforeProbing,
                "device-namespace UNC pet XML path rejected before probing" +
                    (deviceRejected ? " (reason: " + petPathError + ")" : " -- it was ACCEPTED"),
                ref failures,
                output);

            string variableDivisorXml = new Regex(
                @"<x>\s*screenW\+10\s*</x>").Replace(
                    defaultXml, "<x>1/(screenW-17)</x>", 1);
            Check(CompanionXmlValidator.TryParse(
                    variableDivisorXml, out parsed, out xmlError),
                "pet XML admits variable-dependent divisors" + FormatError(xmlError),
                ref failures, output);

            string constantZeroDivisorXml = new Regex(
                @"<x>\s*screenW\+10\s*</x>").Replace(
                    defaultXml, "<x>1/0</x>", 1);
            Check(!CompanionXmlValidator.TryParse(
                    constantZeroDivisorXml, out parsed, out xmlError),
                "pet XML rejects known zero divisors",
                ref failures, output);

            string dtd = "<?xml version=\"1.0\"?><!DOCTYPE animations [<!ENTITY xxe SYSTEM \"file:///c:/windows/win.ini\">]>" +
                         "<animations xmlns=\"https://esheep.petrucci.ch/\"><header><author>&xxe;</author></header></animations>";
            Check(!CompanionXmlValidator.TryParse(dtd, out parsed, out xmlError),
                "DTD input rejected", ref failures, output);

            string zeroTiles = new Regex(@"<tilesx>\s*\d+\s*</tilesx>").Replace(
                defaultXml, "<tilesx>0</tilesx>", 1);
            Check(!CompanionXmlValidator.TryParse(zeroTiles, out parsed, out xmlError),
                "zero tile count rejected", ref failures, output);
        }

        private static void CheckRetainedLocalXmlAdmission(
            ref int failures,
            TextWriter output)
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "DesktopAICompanion-retained-xml-" +
                    Guid.NewGuid().ToString("N"));
            string directory = Path.Combine(root, "pet");
            string movedDirectory = Path.Combine(root, "pet-moved");
            string path = Path.Combine(directory, "animations.xml");
            const string expected = "<animations />";
            bool writeBlocked = false;
            bool directorySwapBlocked = false;
            CompanionXmlValidator.RetainedLocalXmlFile retained = null;
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(
                    path,
                    expected,
                    new UTF8Encoding(false, true));
                CompanionXmlValidator.LocalXmlHandleOpenedForDiagnostics =
                    delegate(string retainedPath)
                    {
                        try
                        {
                            File.WriteAllText(
                                retainedPath,
                                "<attacker />",
                                new UTF8Encoding(false, true));
                        }
                        catch (IOException)
                        {
                            writeBlocked = true;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            writeBlocked = true;
                        }

                        try
                        {
                            Directory.Move(directory, movedDirectory);
                        }
                        catch (IOException)
                        {
                            directorySwapBlocked = true;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            directorySwapBlocked = true;
                        }
                    };

                string error;
                bool opened = CompanionXmlValidator.TryOpenLocalXmlFile(
                    path,
                    out retained,
                    out error);
                string observed = null;
                if (opened)
                {
                    using (retained)
                    using (var stream = retained.OpenRead(4096))
                    using (var reader = new StreamReader(
                        stream,
                        new UTF8Encoding(false, true),
                        true,
                        1024))
                        observed = reader.ReadToEnd();
                    retained = null;
                }
                Check(
                    opened &&
                    writeBlocked &&
                    directorySwapBlocked &&
                    observed == expected,
                    "local pet admission retains the validated file and directory chain" +
                        FormatError(error),
                    ref failures,
                    output);
            }
            catch (Exception ex)
            {
                Check(
                    false,
                    "retained local pet admission threw " +
                        ex.GetType().Name + ": " + ex.Message,
                    ref failures,
                    output);
            }
            finally
            {
                CompanionXmlValidator.LocalXmlHandleOpenedForDiagnostics = null;
                if (retained != null) retained.Dispose();
                try
                {
                    if (Directory.Exists(root))
                        Directory.Delete(root, true);
                }
                catch { }
            }
        }

        private static void CheckIconDirectoryPreflight(
            string defaultXml,
            ref int failures,
            TextWriter output)
        {
            byte[] hugePngHeader = BuildPngHeader(8192, 8192);
            byte[] onePixelPngHeader = BuildPngHeader(1, 1);

            // Each case names the refusal it expects (N-audit-1106-027). Every icon error starts "pet icon"
            // and says "ICO", so a check that accepted any message holding "ICO" could not tell which rule
            // refused: with the entry-count bound removed, the old 22-byte fixture was refused as a
            // truncated directory and the count check still passed.
            CheckRejectedIcon(
                defaultXml,
                BuildIcon(
                    new[] { 1 },
                    new[] { 1 },
                    new[] { hugePngHeader },
                    null),
                "directory/payload dimension mismatch",
                "ICO embedded dimensions cannot exceed their directory declaration",
                ref failures,
                output);

            // One entry past the bound, each a whole, in-range, non-overlapping 1x1 payload, so the count
            // rule is the only preflight rule that can refuse it (no truncated directory, no bad range).
            int excessiveCount = CompanionXmlValidator.MaximumIconEntries + 1;
            var excessiveSizes = new int[excessiveCount];
            var excessivePayloads = new byte[excessiveCount][];
            for (int index = 0; index < excessiveCount; index++)
            {
                excessiveSizes[index] = 1;
                excessivePayloads[index] = onePixelPngHeader;
            }
            CheckRejectedIcon(
                defaultXml,
                BuildIcon(
                    excessiveSizes,
                    excessiveSizes,
                    excessivePayloads,
                    null),
                "excessive ICO directory entry count",
                "ICO entry count is bounded before decoding",
                ref failures,
                output);

            int sharedOffset = 6 + 2 * 16;
            CheckRejectedIcon(
                defaultXml,
                BuildIcon(
                    new[] { 1, 1 },
                    new[] { 1, 1 },
                    new[] { onePixelPngHeader, onePixelPngHeader },
                    new[] { sharedOffset, sharedOffset }),
                "overlapping ICO payloads",
                "overlapping ICO payloads are rejected before decoding",
                ref failures,
                output);

            CheckRejectedIcon(
                defaultXml,
                BuildIcon(
                    new[] { 1 },
                    new[] { 1 },
                    new[] { onePixelPngHeader },
                    new[] { 4096 }),
                "out-of-range ICO payload",
                "out-of-range ICO payloads are rejected before decoding",
                ref failures,
                output);
        }

        private static void CheckRejectedIcon(
            string defaultXml,
            byte[] icon,
            string expectedRefusal,
            string name,
            ref int failures,
            TextWriter output)
        {
            string replacement =
                "<icon><![CDATA[" +
                Convert.ToBase64String(icon) +
                "]]></icon>";
            string xml = new Regex(
                @"<icon\b[^>]*>.*?</icon>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase).Replace(
                    defaultXml,
                    replacement,
                    1);
            XmlData.RootNode parsed;
            string error;
            Check(
                !CompanionXmlValidator.TryParse(
                    xml,
                    out parsed,
                    out error) &&
                !string.IsNullOrWhiteSpace(error) &&
                error.IndexOf(
                    expectedRefusal,
                    StringComparison.Ordinal) >= 0,
                name + FormatError(error),
                ref failures,
                output);
        }

        private static byte[] BuildIcon(
            int[] widths,
            int[] heights,
            byte[][] payloads,
            int[] forcedOffsets)
        {
            int count = payloads.Length;
            int directoryBytes = checked(6 + count * 16);
            int payloadBytes = 0;
            for (int index = 0; index < count; index++)
                payloadBytes = checked(payloadBytes + payloads[index].Length);
            var icon = new byte[checked(directoryBytes + payloadBytes)];
            icon[2] = 1;
            WriteLittleEndianUInt16(icon, 4, count);
            int nextOffset = directoryBytes;
            for (int index = 0; index < count; index++)
            {
                int entry = 6 + index * 16;
                icon[entry] = widths[index] == 256
                    ? (byte)0
                    : (byte)widths[index];
                icon[entry + 1] = heights[index] == 256
                    ? (byte)0
                    : (byte)heights[index];
                icon[entry + 4] = 1;
                icon[entry + 6] = 32;
                WriteLittleEndianUInt32(
                    icon,
                    entry + 8,
                    (uint)payloads[index].Length);
                int declaredOffset =
                    forcedOffsets == null
                        ? nextOffset
                        : forcedOffsets[index];
                WriteLittleEndianUInt32(
                    icon,
                    entry + 12,
                    (uint)declaredOffset);
                Buffer.BlockCopy(
                    payloads[index],
                    0,
                    icon,
                    nextOffset,
                    payloads[index].Length);
                nextOffset += payloads[index].Length;
            }
            return icon;
        }

        private static byte[] BuildPngHeader(int width, int height)
        {
            var header = new byte[24];
            byte[] signature =
            {
                0x89, 0x50, 0x4e, 0x47,
                0x0d, 0x0a, 0x1a, 0x0a
            };
            Buffer.BlockCopy(signature, 0, header, 0, signature.Length);
            header[11] = 13;
            header[12] = 0x49;
            header[13] = 0x48;
            header[14] = 0x44;
            header[15] = 0x52;
            WriteBigEndianInt32(header, 16, width);
            WriteBigEndianInt32(header, 20, height);
            return header;
        }

        private static void WriteLittleEndianUInt16(
            byte[] bytes,
            int offset,
            int value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
        }

        private static void WriteLittleEndianUInt32(
            byte[] bytes,
            int offset,
            uint value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
            bytes[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteBigEndianInt32(
            byte[] bytes,
            int offset,
            int value)
        {
            bytes[offset] = (byte)(value >> 24);
            bytes[offset + 1] = (byte)(value >> 16);
            bytes[offset + 2] = (byte)(value >> 8);
            bytes[offset + 3] = (byte)value;
        }

        private static void CheckAboutLinkPolicy(
            ref int failures,
            TextWriter output)
        {
            string normalized;
            bool allowed = WebLinks.TryNormalizeHttpsLink(
                "https://example.com/pet",
                out normalized);
            bool httpRejected = !WebLinks.TryNormalizeHttpsLink(
                "http://example.com/pet",
                out normalized);
            bool userInfoRejected = !WebLinks.TryNormalizeHttpsLink(
                "https://user:secret@example.com/pet",
                out normalized);
            bool nonWebRejected = !WebLinks.TryNormalizeHttpsLink(
                "file:///C:/Windows/win.ini",
                out normalized);
            Check(
                allowed &&
                httpRejected &&
                userInfoRejected &&
                nonWebRejected,
                "pet-supplied About links allow only HTTPS without userinfo",
                ref failures,
                output);

            // The project-doc allowlist as the predicate the About window now renders by (RA-312): one rule
            // decides both whether a doc link is drawn live and whether a click opens it, so the two cannot
            // disagree the way the render-anything default and the click policy did.
            bool docAllowed = WebLinks.IsProjectDocLink(
                "https://github.com/bigfnj/desktop-ai-companion/blob/main/README.md");
            bool docOtherHostRejected = !WebLinks.IsProjectDocLink(
                "https://example.com/bigfnj/desktop-ai-companion/README.md");
            bool docOtherPathRejected = !WebLinks.IsProjectDocLink(
                "https://github.com/someone-else/desktop-ai-companion/README.md");
            bool docHttpRejected = !WebLinks.IsProjectDocLink(
                "http://github.com/bigfnj/desktop-ai-companion/README.md");
            Check(
                docAllowed &&
                docOtherHostRejected &&
                docOtherPathRejected &&
                docHttpRejected,
                "project-doc links allow only the repository's own HTTPS pages",
                ref failures,
                output);
        }

        private static void CheckPetXmlResourceLimits(
            string defaultXml,
            ref int failures,
            TextWriter output)
        {
            // Pinned to the LITERAL on both sides. MaximumSpriteTiles is DEFINED as SpriteFrameStore.MaximumFrames,
            // so comparing the two to each other could never fail (F300). What can drift is the VALUE against
            // the converter's one remaining literal copy (tools/ShimejiConvert.Engine/ValidatorResources.cs,
            // held to Xml.cs by that project's AssertSpriteFrameLimit target); SpriteSheetBuilder.cs reads
            // CompanionXmlValidator.MaximumSpriteTiles since F462 and is no longer a copy (RA-261), so a change to
            // the shared constant now fails here and names the one file that still carries the number.
            Check(
                CompanionXmlValidator.MaximumSpriteTiles == 1024 &&
                SpriteFrameStore.MaximumFrames == 1024,
                "pet validator and runtime share the sprite-tile limit (1024, copied literally by the " +
                    "converter's ValidatorResources.cs)",
                ref failures,
                output);

            XmlData.RootNode parsed;
            string error;
            string excessiveTiles = new Regex(
                @"<tilesx>\s*\d+\s*</tilesx>").Replace(
                    defaultXml,
                    "<tilesx>256</tilesx>",
                    1);
            excessiveTiles = new Regex(
                @"<tilesy>\s*\d+\s*</tilesy>").Replace(
                    excessiveTiles,
                    "<tilesy>5</tilesy>",
                    1);
            Check(
                !CompanionXmlValidator.TryParse(
                    excessiveTiles,
                    out parsed,
                    out error) &&
                error != null &&
                error.IndexOf(
                    "too many tiles",
                    StringComparison.OrdinalIgnoreCase) >= 0,
                "pet XML rejects sprite sheets over the runtime's 1,024-tile limit",
                ref failures,
                output);

            string maximumTransitions = BuildTransitionLimitXml(
                defaultXml,
                CompanionXmlValidator.MaximumTransitions);
            Check(
                CompanionXmlValidator.TryParse(
                    maximumTransitions,
                    out parsed,
                    out error),
                "pet XML accepts exactly 256 transitions" + FormatError(error),
                ref failures,
                output);

            string excessiveTransitions = BuildTransitionLimitXml(
                defaultXml,
                CompanionXmlValidator.MaximumTransitions + 1);
            Check(
                !CompanionXmlValidator.TryParse(
                    excessiveTransitions,
                    out parsed,
                    out error) &&
                error != null &&
                error.IndexOf(
                    "too many transitions",
                    StringComparison.OrdinalIgnoreCase) >= 0,
                "pet XML rejects transition sets over 256 entries",
                ref failures,
                output);
        }

        /// <summary>
        /// Animation reachability: which animations can never play. Salvaged from the PetTester tool, whose
        /// copy of this walk was fused to a WinForms form and so was never run by CI. The two rules asserted
        /// here are the ones a naive graph walk gets wrong, and both silently HIDE a dead animation from the
        /// pet's author rather than failing loudly.
        /// </summary>
        private static void CheckAnimationReachability(
            string defaultXml,
            ref int failures,
            TextWriter output)
        {
            XmlData.RootNode parsed;
            string error;

            // The shipped pet must have no dead animations: this is also the baseline that proves the walk
            // is not simply declaring everything unreachable.
            // The loader's verdict is asserted rather than discarded (RA-262), so a loader that refused a fixture
            // the validator accepted fails by name instead of as a NullReferenceException from LoadAnimations.
            // The sheet is staged along the way (the graph-only overload went with RA-270), which costs
            // milliseconds across three fixtures.
            if (CompanionXmlValidator.TryParse(defaultXml, out parsed, out error))
            {
                using (var xml = new Xml(1))
                using (var animations = new Animations(xml))
                {
                    bool loaded = xml.TryReadXml(defaultXml, out error);
                    Check(loaded, "the bundled pet loads for the reachability walk" + (loaded ? "" : FormatError(error)), ref failures, output);
                    xml.LoadAnimations(animations);
                    Check(
                        AnimationReachability.FindUnreachable(parsed, animations).Count == 0,
                        "every animation in the bundled pet is reachable",
                        ref failures,
                        output);
                }
            }
            else
            {
                Check(false, "bundled pet XML parses for the reachability walk" + FormatError(error), ref failures, output);
            }

            // Rule 1: a child edge is parent-gated. Animation 1000 is an orphan, and 1001 is reachable ONLY
            // through 1000's child link, so BOTH must be reported -- a walk that seeds child targets as roots
            // would call 1001 reachable and hide half a broken pet.
            string childFixture = BuildUnreachablePairXml(defaultXml, 1000, 1001, true);
            if (CompanionXmlValidator.TryParse(childFixture, out parsed, out error))
            {
                using (var xml = new Xml(1))
                using (var animations = new Animations(xml))
                {
                    bool loaded = xml.TryReadXml(childFixture, out error);
                    Check(loaded, "the parent-gated child fixture loads" + (loaded ? "" : FormatError(error)), ref failures, output);
                    xml.LoadAnimations(animations);
                    List<int> dead = AnimationReachability.FindUnreachable(parsed, animations);
                    Check(
                        dead.Contains(1000) && dead.Contains(1001),
                        "a child target stays unreachable until its parent is reachable",
                        ref failures,
                        output);
                }
            }
            else
            {
                Check(false, "the parent-gated child fixture parses" + FormatError(error), ref failures, output);
            }

            // Rule 2: a probability-0 transition is written but can never be taken, so it is not an edge.
            string zeroFixture = BuildUnreachablePairXml(defaultXml, 1002, 0, false);
            if (CompanionXmlValidator.TryParse(zeroFixture, out parsed, out error))
            {
                using (var xml = new Xml(1))
                using (var animations = new Animations(xml))
                {
                    bool loaded = xml.TryReadXml(zeroFixture, out error);
                    Check(loaded, "the zero-probability fixture loads" + (loaded ? "" : FormatError(error)), ref failures, output);
                    xml.LoadAnimations(animations);
                    Check(
                        AnimationReachability.FindUnreachable(parsed, animations).Contains(1002),
                        "a zero-probability transition does not make its target reachable",
                        ref failures,
                        output);
                }
            }
            else
            {
                Check(false, "the zero-probability fixture parses" + FormatError(error), ref failures, output);
            }
        }

        /// <summary>
        /// Clone the first animation under new ids to build a reachability fixture. Every cloned transition is
        /// self-looped so the clone introduces no edges of its own; the only way in is the edge this method
        /// then adds -- a parent-gated child link (childLink) or a zero-probability transition from the
        /// already-reachable animation 1.
        /// </summary>
        private static string BuildUnreachablePairXml(string source, int firstId, int secondId, bool childLink)
        {
            var document = new XmlDocument { XmlResolver = null };
            document.LoadXml(source);
            var ns = new XmlNamespaceManager(document.NameTable);
            ns.AddNamespace("p", document.DocumentElement.NamespaceURI);

            XmlNode animations = document.SelectSingleNode("/p:animations/p:animations", ns);
            var template = (XmlElement)document.SelectSingleNode("/p:animations/p:animations/p:animation[@id='1']", ns);

            AppendClone(document, ns, animations, template, firstId);
            if (childLink) AppendClone(document, ns, animations, template, secondId);

            if (childLink)
            {
                XmlNode childs = document.SelectSingleNode("/p:animations/p:childs", ns);
                var child = (XmlElement)document.SelectSingleNode("/p:animations/p:childs/p:child[1]", ns).CloneNode(true);
                child.SetAttribute("animationid", firstId.ToString(CultureInfo.InvariantCulture));
                XmlNode next = child.SelectSingleNode("p:next", ns);
                if (next != null) next.InnerText = secondId.ToString(CultureInfo.InvariantCulture);
                childs.AppendChild(child);
            }
            else
            {
                // A zero-probability edge from the reachable animation 1 to the clone.
                XmlNode sequence = document.SelectSingleNode("/p:animations/p:animations/p:animation[@id='1']/p:sequence", ns);
                XmlElement zero = document.CreateElement("next", document.DocumentElement.NamespaceURI);
                zero.SetAttribute("probability", "0");
                zero.InnerText = firstId.ToString(CultureInfo.InvariantCulture);
                sequence.AppendChild(zero);
            }

            return document.OuterXml;
        }

        private static void AppendClone(
            XmlDocument document,
            XmlNamespaceManager ns,
            XmlNode animations,
            XmlElement template,
            int id)
        {
            var clone = (XmlElement)template.CloneNode(true);
            clone.SetAttribute("id", id.ToString(CultureInfo.InvariantCulture));
            // Self-loop every transition so the clone cannot reach (or be reached by) anything else.
            foreach (XmlNode next in clone.SelectNodes(".//p:next", ns))
                next.InnerText = id.ToString(CultureInfo.InvariantCulture);
            animations.AppendChild(clone);
        }

        private static string BuildTransitionLimitXml(string source, int count)
        {
            var sequence = new StringBuilder(
                "<sequence repeat=\"1\" repeatfrom=\"0\"><frame>0</frame>");
            for (int index = 0; index < count; index++)
                sequence.Append("<next probability=\"1\">1</next>");
            sequence.Append("</sequence>");
            return new Regex(
                @"<sequence\b[^>]*>.*?</sequence>",
                RegexOptions.Singleline).Replace(
                    source,
                    sequence.ToString(),
                    1);
        }

        private static void CheckAudioValidation(
            string defaultXml,
            ref int failures,
            TextWriter output)
        {
            byte[] invalidAudio = Encoding.ASCII.GetBytes("not-an-mp3");
            string audioError;
            Check(
                !Mp3Format.LooksLikeMp3(invalidAudio, out audioError) &&
                !string.IsNullOrWhiteSpace(audioError),
                "invalid MP3 data fails the base header sanity check",
                ref failures,
                output);

            int rootClose = defaultXml.LastIndexOf(
                "</animations>",
                StringComparison.OrdinalIgnoreCase);
            string invalidAudioXml =
                defaultXml.Insert(
                    rootClose,
                    "<sounds><sound animationid=\"1\">" +
                    "<probability>100</probability><loop>0</loop>" +
                    "<base64>" + Convert.ToBase64String(invalidAudio) +
                    "</base64></sound></sounds>");
            XmlData.RootNode parsed;
            string xmlError;
            Check(
                !CompanionXmlValidator.TryParse(
                    invalidAudioXml,
                    out parsed,
                    out xmlError) &&
                xmlError != null &&
                xmlError.IndexOf(
                    "usable MP3",
                    StringComparison.OrdinalIgnoreCase) >= 0,
                "pet XML rejects audio that cannot be decoded as MP3",
                ref failures,
                output);

            using (var xml = new Xml())
            using (var animations = new Animations(xml))
            {
                animations.AddSound(
                    1,
                    100,
                    0,
                    Convert.ToBase64String(invalidAudio));
                Check(
                    !animations.SheepSound.ContainsKey(1),
                    "failed sounds are not inserted into the animation dictionary",
                    ref failures,
                    output);

                // A structurally-valid MP3 (MPEG frame sync) is accepted and its raw bytes are carried for
                // the Sound module; the base itself does not decode or open an audio device.
                byte[] validAudio = ValidMp3Fixture();
                animations.AddSound(2, 100, 3, Convert.ToBase64String(validAudio));
                List<TSound> variants;
                Check(
                    animations.SheepSound.TryGetValue(2, out variants) &&
                    variants.Count == 1 &&
                    variants[0].Data != null &&
                    variants[0].Data.Length == validAudio.Length,
                    "valid MP3 is accepted and its raw bytes are carried (no decode in the base)",
                    ref failures,
                    output);
            }
        }

        private static void CheckSharedSpriteFrameOwnership(
            ref int failures,
            TextWriter output)
        {
            SynchronizationContext previousSynchronizationContext =
                SynchronizationContext.Current;
            Bitmap unownedFrame = null;
            Xml xml = null;
            Animations animations = null;
            FormCompanion firstRoot = null;
            FormCompanion secondRoot = null;
            FormCompanion child = null;
            FormCompanion failedRoot = null;
            try
            {
                unownedFrame = new Bitmap(3, 1);
                unownedFrame.SetPixel(0, 0, Color.Red);
                unownedFrame.SetPixel(1, 0, Color.Green);
                unownedFrame.SetPixel(2, 0, Color.Blue);

                xml = new Xml(
                    new List<Bitmap> { unownedFrame },
                    unownedFrame.Width,
                    unownedFrame.Height);
                unownedFrame = null;
                animations = new Animations(xml);
                firstRoot = new FormCompanion(animations, xml);
                secondRoot = new FormCompanion(animations, xml);

                Bitmap firstOriginal =
                    (Bitmap)firstRoot.SpriteFrameForDiagnostics(0);
                Bitmap secondOriginal =
                    (Bitmap)secondRoot.SpriteFrameForDiagnostics(0);
                Check(
                    ReferenceEquals(firstOriginal, secondOriginal),
                    "root pets share the original sprite frame",
                    ref failures,
                    output);

                firstRoot.FlipOrientationForDiagnostics();
                Bitmap firstFlipped =
                    (Bitmap)firstRoot.SpriteFrameForDiagnostics(0);
                Bitmap cachedFlipped =
                    (Bitmap)firstRoot.SpriteFrameForDiagnostics(0);
                Check(
                    firstOriginal.GetPixel(0, 0).ToArgb() ==
                        Color.Red.ToArgb() &&
                    firstOriginal.GetPixel(2, 0).ToArgb() ==
                        Color.Blue.ToArgb(),
                    "flipping a pet leaves the original frame unchanged",
                    ref failures,
                    output);
                Check(
                    firstFlipped.GetPixel(0, 0).ToArgb() ==
                        Color.Blue.ToArgb() &&
                    firstFlipped.GetPixel(2, 0).ToArgb() ==
                        Color.Red.ToArgb(),
                    "shared flipped sprite frame mirrors asymmetric pixels",
                    ref failures,
                    output);
                Check(
                    ReferenceEquals(firstFlipped, cachedFlipped),
                    "flipped sprite frame is cached by identity",
                    ref failures,
                    output);
                Check(
                    xml.MaterializedFlippedFrameCount == 1 &&
                    xml.MaterializedFlippedFrameCount <= xml.SpriteCount,
                    "lazy flipped-frame ownership remains bounded",
                    ref failures,
                    output);

                child = firstRoot.CreateUnshownChildForDiagnostics();
                Check(
                    child.IsMovingLeftForDiagnostics ==
                        firstRoot.IsMovingLeftForDiagnostics &&
                    ReferenceEquals(
                        child.SpriteFrameForDiagnostics(0),
                        firstFlipped),
                    "child inherits orientation and shared sprite identity",
                    ref failures,
                    output);

                bool initializationFailed = false;
                try
                {
                    StartUp.CreateAndInitializeOwnedPet(
                        delegate
                        {
                            failedRoot = new FormCompanion(animations, xml);
                            return failedRoot;
                        },
                        delegate(FormCompanion ignored)
                        {
                            throw new InvalidOperationException(
                                "diagnostic initialization failure");
                        });
                }
                catch (InvalidOperationException)
                {
                    initializationFailed = true;
                }
                Check(
                    initializationFailed &&
                    failedRoot != null &&
                    failedRoot.IsDisposed,
                    "failed root-form initialization disposes the unowned form",
                    ref failures,
                    output);
            }
            catch (Exception ex)
            {
                Check(
                    false,
                    "shared sprite-frame ownership regression: " +
                        ex.GetType().Name + ": " + ex.Message,
                    ref failures,
                    output);
            }
            finally
            {
                if (child != null) child.Dispose();
                if (secondRoot != null) secondRoot.Dispose();
                if (firstRoot != null) firstRoot.Dispose();
                if (failedRoot != null) failedRoot.Dispose();
                if (animations != null) animations.Dispose();
                if (xml != null) xml.Dispose();
                if (unownedFrame != null) unownedFrame.Dispose();
                SynchronizationContext.SetSynchronizationContext(
                    previousSynchronizationContext);
            }
        }

        private static void CheckCrossSessionLock(
            ref int failures,
            TextWriter output)
        {
            string directory = Path.Combine(
                Path.GetTempPath(),
                "DesktopAICompanion-cross-session-lock-" + Guid.NewGuid().ToString("N"));
            IDisposable held = null;
            try
            {
                Directory.CreateDirectory(directory);
                string dataPath = Path.Combine(directory, "settings.json");
                string name = CrossSessionLock.BuildGlobalMutexName(
                    "SecuritySelfTest",
                    dataPath);
                held = CrossSessionLock.TryAcquire(name, dataPath, 1000);
                bool blockedWhileHeld = !Task.Run(delegate
                {
                    using (IDisposable contender =
                        CrossSessionLock.TryAcquire(name, dataPath, 100))
                        return contender != null;
                }).GetAwaiter().GetResult();

                if (held != null)
                {
                    held.Dispose();
                    held = null;
                }
                bool acquiredAfterRelease = Task.Run(delegate
                {
                    using (IDisposable contender =
                        CrossSessionLock.TryAcquire(name, dataPath, 1000))
                        return contender != null;
                }).GetAwaiter().GetResult();
                Check(
                    name.StartsWith(@"Global\", StringComparison.Ordinal) &&
                    blockedWhileHeld &&
                    acquiredAfterRelease,
                    "cross-session lock is global, exclusive, and reusable",
                    ref failures,
                    output);
            }
            catch (Exception ex)
            {
                Check(
                    false,
                    "cross-session lock self-test threw " +
                    ex.GetType().Name + ": " + ex.Message,
                    ref failures,
                    output);
            }
            finally
            {
                if (held != null) held.Dispose();
                try
                {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, true);
                }
                catch
                {
                    Check(
                        false,
                        "cross-session lock self-test cleanup",
                        ref failures,
                        output);
                }
            }
        }

        /// <summary>
        /// The test-side bound on a deadline check. Every handler in CheckSecureDownloadDeadline blocks
        /// until SecureDownload's deadline token fires, so a SecureDownload that stopped cancelling would
        /// have blocked <c>.GetAwaiter().GetResult()</c> forever: the gate hung for the CI job's 30-minute
        /// timeout with no check named, and the <c>Elapsed &lt; 5 s</c> clause beside each check, evaluated
        /// only after the call returned, could never observe the one failure it was written for (F301).
        /// Waits at most five seconds; the verdict names what happened when the download did not end in
        /// the TimeoutException the check expects.
        /// </summary>
        private static bool TimedOutWithinBound(Task<byte[]> download, out string outcome)
        {
            try
            {
                if (!download.Wait(TimeSpan.FromSeconds(5)))
                {
                    outcome = "the deadline did not fire within 5 s, so the wait was abandoned";
                    return false;
                }
                outcome = "the download completed instead of timing out";
                return false;
            }
            catch (AggregateException ex)
            {
                Exception inner = ex;
                while (inner is AggregateException && inner.InnerException != null) inner = inner.InnerException;
                if (inner is TimeoutException)
                {
                    outcome = "timed out";
                    return true;
                }
                outcome = "threw " + inner.GetType().Name + ": " + inner.Message;
                return false;
            }
        }

        private static void CheckSecureDownloadDeadline(
            ref int failures,
            TextWriter output)
        {
            // TimedOutWithinBound is the whole wait bound (5 s test-side, F301), so the four
            // `stopwatch.Elapsed < 5 s` conjuncts that used to sit beside it could never fail on their own,
            // and their one theoretical failure would have printed no outcome (RA-263). Gone.
            string outcome;
            bool headersTimedOut;
            using (var handler = new BlockingHeadersHandler())
            using (var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://example.invalid/headers"))
            {
                headersTimedOut = TimedOutWithinBound(
                    SecureDownload.DownloadBytesAsync(
                        handler,
                        request,
                        1024,
                        TimeSpan.FromMilliseconds(150),
                        CancellationToken.None),
                    out outcome);
            }
            Check(
                headersTimedOut,
                "catalog deadline bounds response headers" + (headersTimedOut ? "" : " -- " + outcome),
                ref failures,
                output);

            bool ignoredHeadersTimedOut;
            var ignoredHeadersHandler =
                new CancellationIgnoringHeadersHandler();
            using (var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://example.invalid/ignored-headers"))
            {
                ignoredHeadersTimedOut = TimedOutWithinBound(
                    SecureDownload.DownloadBytesAsync(
                        ignoredHeadersHandler,
                        request,
                        1024,
                        TimeSpan.FromMilliseconds(150),
                        CancellationToken.None),
                    out outcome);
            }
            ignoredHeadersHandler.CompleteResponse();
            bool lateResponseDisposed = SpinWait.SpinUntil(
                delegate
                {
                    return ignoredHeadersHandler.ResponseContentDisposed;
                },
                TimeSpan.FromSeconds(2));
            ignoredHeadersHandler.Dispose();
            Check(
                ignoredHeadersTimedOut &&
                lateResponseDisposed,
                "catalog deadline races cancellation-ignoring headers and disposes the late response" +
                    (ignoredHeadersTimedOut ? "" : " -- " + outcome),
                ref failures,
                output);

            bool streamAcquisitionTimedOut;
            var streamHandler = new BlockingReadAsStreamHandler();
            using (streamHandler)
            using (var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://example.invalid/stream-acquisition"))
            {
                streamAcquisitionTimedOut = TimedOutWithinBound(
                    SecureDownload.DownloadBytesAsync(
                        streamHandler,
                        request,
                        1024,
                        TimeSpan.FromMilliseconds(150),
                        CancellationToken.None),
                    out outcome);
            }
            Check(
                streamAcquisitionTimedOut &&
                streamHandler.ContentDisposed,
                "catalog deadline bounds cancellation-ignoring response stream acquisition" +
                    (streamAcquisitionTimedOut ? "" : " -- " + outcome),
                ref failures,
                output);

            bool bodyTimedOut;
            var bodyHandler = new BlockingBodyHandler();
            using (bodyHandler)
            using (var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://example.invalid/body"))
            {
                bodyTimedOut = TimedOutWithinBound(
                    SecureDownload.DownloadBytesAsync(
                        bodyHandler,
                        request,
                        1024,
                        TimeSpan.FromMilliseconds(150),
                        CancellationToken.None),
                    out outcome);
            }
            Check(
                bodyTimedOut &&
                bodyHandler.StreamDisposed,
                "catalog deadline bounds cancellation-ignoring response body and disposes it" +
                    (bodyTimedOut ? "" : " -- " + outcome),
                ref failures,
                output);
        }

        /// <summary>
        /// The catalog and download reliability of feature/host-catalog, driven through fake handlers and
        /// streams (no network): the one retry a status-less failure gets and what is never retried
        /// (N-catalog-insight-02), the stall timeout and size-scaled cap an asset download gets while the catalog
        /// keeps its deadline (-03), the reason a hash mismatch is refused with (-01), and the production
        /// handler's proxy credentials (-04). Each label puts its measured outcome last.
        /// </summary>
        private static void CheckSecureDownloadReliability(
            ref int failures,
            TextWriter output)
        {
            byte[] payload = Encoding.ASCII.GetBytes("verified payload");
            string served = "completed " + payload.Length.ToString(CultureInfo.InvariantCulture) + " bytes";

            // ---- N-catalog-insight-02: one retry, of a request that never got a response ----
            var flaky = new ScriptedHandler(delegate (int send)
            {
                if (send == 1)
                    throw new HttpRequestException("No such host is known. (raw.githubusercontent.com:443)");
                return Answer(HttpStatusCode.OK, new MemoryStream(payload), -1);
            });
            Stopwatch retryClock = Stopwatch.StartNew();
            string flakyOutcome = DownloadOutcome(DownloadThrough(flaky, 1024, SecureDownload.CatalogLimits));
            long retryMs = retryClock.ElapsedMilliseconds;
            Check(
                flakyOutcome == served && flaky.Sends == 2 && retryMs >= 400,
                "a failure with no HTTP status (DNS, TLS, reset) is retried once after a pause and the second answer is used (" +
                    flakyOutcome + ", sends=" + flaky.Sends + ", " + retryMs + " ms)",
                ref failures,
                output);

            var notFound = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.NotFound, new MemoryStream(new byte[0]), -1);
            });
            string notFoundOutcome = DownloadOutcome(DownloadThrough(notFound, 1024, SecureDownload.CatalogLimits));
            var redirected = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.Found, new MemoryStream(new byte[0]), -1);
            });
            string redirectedOutcome = DownloadOutcome(DownloadThrough(redirected, 1024, SecureDownload.CatalogLimits));
            Check(
                notFoundOutcome.StartsWith("threw HttpRequestException: ", StringComparison.Ordinal) && notFound.Sends == 1 &&
                redirectedOutcome == "threw HttpRequestException: Catalog redirects are not permitted." && redirected.Sends == 1,
                "WITNESS a response with a status is never retried, a 404 nor a refused 3xx whose exception carries none (" +
                    notFoundOutcome + ", sends=" + notFound.Sends + "; " + redirectedOutcome + ", sends=" + redirected.Sends + ")",
                ref failures,
                output);

            // ---- N-host-catalog-01: the shared response handler names the request kind it refuses ----
            // The catalog fetch and every asset download share one response handler, so a module download refused
            // for a redirect or its size said "Catalog ...". The limits carry the subject; the catalog's own words
            // are pinned by the WITNESS above and the one below.
            var assetRedirected = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.Found, new MemoryStream(new byte[0]), -1);
            });
            string assetRedirectedOutcome = DownloadOutcome(DownloadThrough(assetRedirected, 1024, SecureDownload.AssetLimits));
            Check(
                assetRedirectedOutcome == "threw HttpRequestException: Download redirects are not permitted.",
                "a refused redirect of an asset download says Download, not Catalog (" + assetRedirectedOutcome + ")",
                ref failures,
                output);
            var assetDeclaredTooLarge = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new MemoryStream(new byte[2048]), 2048);
            });
            string assetDeclaredOutcome = DownloadOutcome(DownloadThrough(assetDeclaredTooLarge, 1024, SecureDownload.AssetLimits));
            Check(
                assetDeclaredOutcome == "threw InvalidDataException: Download response exceeds its size limit.",
                "an asset download whose declared length is over its limit says Download, not Catalog (" + assetDeclaredOutcome + ")",
                ref failures,
                output);
            // A PacedStream, not a MemoryStream: StreamContent over a seekable stream computes a Content-Length by
            // itself, so a MemoryStream body takes the declared-length refusal above and never reaches the counting one.
            var assetCountedTooLarge = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new PacedStream(1000, 2, 0, PaceEnd.End), -1);
            });
            string assetCountedOutcome = DownloadOutcome(DownloadThrough(assetCountedTooLarge, 1024, SecureDownload.AssetLimits));
            Check(
                assetCountedOutcome == "threw InvalidDataException: Download response exceeds its size limit.",
                "an asset download that runs over its limit with no declared length says Download, not Catalog (" + assetCountedOutcome + ")",
                ref failures,
                output);
            var catalogCountedTooLarge = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new PacedStream(1000, 2, 0, PaceEnd.End), -1);
            });
            string catalogCountedOutcome = DownloadOutcome(DownloadThrough(catalogCountedTooLarge, 1024, SecureDownload.CatalogLimits));
            Check(
                catalogCountedOutcome == "threw InvalidDataException: Catalog response exceeds its size limit.",
                "WITNESS the catalog fetch over its size limit still says Catalog (" + catalogCountedOutcome + ")",
                ref failures,
                output);

            var unreachable = new ScriptedHandler(delegate (int send)
            {
                throw new HttpRequestException("No such host is known. (attempt " + send + ")");
            });
            string unreachableOutcome = DownloadOutcome(DownloadThrough(unreachable, 1024, SecureDownload.CatalogLimits));
            Check(
                unreachableOutcome == "threw HttpRequestException: No such host is known. (attempt 2)" && unreachable.Sends == 2,
                "a second failure with no HTTP status is not retried again, and its own words are the reason (" +
                    unreachableOutcome + ", sends=" + unreachable.Sends + ")",
                ref failures,
                output);

            var cutOff = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new PacedStream(1000, 1, 0, PaceEnd.Fail), -1);
            });
            string cutOffOutcome = DownloadOutcome(DownloadThrough(cutOff, 1024 * 1024, SecureDownload.AssetLimits));
            Check(
                cutOffOutcome.StartsWith("threw IOException: ", StringComparison.Ordinal) && cutOff.Sends == 1,
                "a failure after body bytes were accepted is not retried (" +
                    cutOffOutcome + ", sends=" + cutOff.Sends + ")",
                ref failures,
                output);

            // ---- N-catalog-insight-03: the catalog's deadline, and an asset's stall timeout and sized cap ----
            TimeSpan fortunesCap = SecureDownload.AssetLimits.OverallFor(30481345);
            Check(
                SecureDownload.CatalogLimits.OverallFor(int.MaxValue) == TimeSpan.FromSeconds(60) &&
                SecureDownload.CatalogLimits.Stall == TimeSpan.Zero &&
                SecureDownload.AssetLimits.Stall == TimeSpan.FromSeconds(30) &&
                SecureDownload.AssetLimits.OverallFor(1000) == TimeSpan.FromSeconds(60) &&
                fortunesCap > TimeSpan.FromSeconds(116) && fortunesCap < TimeSpan.FromSeconds(117),
                "the catalog keeps one 60 s deadline; an asset gets a 30 s stall timeout and a cap of its size at 256 KiB/s, " +
                    "never under 60 s (fortunes.zip's 30,481,345 bytes: " +
                    fortunesCap.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)",
                ref failures,
                output);

            // Test-sized limits: a 300 ms floor, a 500 ms stall timer and 4000 bytes a second, so a declared 8000
            // bytes get 2 s and a declared 2000 get the floor's 300 ms raised to 500 ms. maximumBytes is far
            // larger in both, so a cap sized by it (250 s) rather than by the declared length lets both finish.
            // The moving download's 100 ms pauses add up to more than the stall timer, so it finishes only if
            // every read that brings bytes restarts that timer.
            var paced = new SecureDownload.DownloadLimits(
                "Download", TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(500), 4000);
            var moving = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new PacedStream(1000, 8, 100, PaceEnd.End), 8000);
            });
            Stopwatch movingClock = Stopwatch.StartNew();
            string movingOutcome = DownloadOutcome(DownloadThrough(moving, 1000000, paced));
            long movingMs = movingClock.ElapsedMilliseconds;
            Check(
                movingOutcome == "completed 8000 bytes" && movingMs > 500,
                "a slow asset download that keeps moving outlives the floor deadline and the stall timer when its " +
                    "declared size allows it (" + movingOutcome + " in " + movingMs + " ms, floor 300 ms, stall 500 ms)",
                ref failures,
                output);

            var trickle = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new PacedStream(100, 20, 100, PaceEnd.End), 2000);
            });
            string trickleOutcome = DownloadOutcome(DownloadThrough(trickle, 1000000, paced));
            Check(
                trickleOutcome.StartsWith("timed out: The download took longer than the ", StringComparison.Ordinal),
                "the overall cap, sized by the declared length, still stops a download that trickles without stalling (" +
                    trickleOutcome + ")",
                ref failures,
                output);

            var stalling = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new PacedStream(1000, 1, 0, PaceEnd.Stall), -1);
            });
            string stallOutcome = DownloadOutcome(DownloadThrough(stalling, 1000000,
                new SecureDownload.DownloadLimits("Download", TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(200), 4000)));
            Check(
                stallOutcome.StartsWith("timed out: No data arrived for ", StringComparison.Ordinal),
                "WITNESS a stalled asset download still fails, with its own reason rather than the deadline's (" +
                    stallOutcome + ")",
                ref failures,
                output);

            // ---- N-catalog-insight-01: a hash mismatch is still refused, and now says why it may happen ----
            const string assetUrl =
                "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/modules-dist/selftest.zip";
            var asset = new ScriptedHandler(delegate
            {
                return Answer(HttpStatusCode.OK, new MemoryStream(payload), -1);
            });
            string mismatchOutcome = DownloadOutcome(RemoteCatalogClient.DownloadVerifiedAsync(
                assetUrl, SecureDownload.Sha256Hex(Encoding.ASCII.GetBytes("the previous payload")), 1024, asset,
                CancellationToken.None));
            Check(
                mismatchOutcome.StartsWith("threw InvalidDataException: Downloaded content failed SHA-256 verification",
                    StringComparison.Ordinal),
                "a catalog asset that fails SHA-256 verification is refused and none of its bytes are returned (" +
                    mismatchOutcome + ")",
                ref failures,
                output);
            string mismatchReason = mismatchOutcome.StartsWith("threw InvalidDataException: ", StringComparison.Ordinal)
                ? mismatchOutcome.Substring("threw InvalidDataException: ".Length) : "";
            Check(
                mismatchReason.Contains("so nothing was installed") &&
                mismatchReason.Contains("five minutes after the catalog is published") &&
                mismatchReason.Contains("old and new files") &&
                mismatchReason.EndsWith("try again shortly.", StringComparison.Ordinal) &&
                mismatchReason.Length <= 200,
                "the hash-mismatch reason says a catalog published minutes ago can be served out of step, to try again " +
                    "shortly, and fits the pane's 200 characters (" + mismatchReason.Length + ")",
                ref failures,
                output);
            string matchOutcome = DownloadOutcome(RemoteCatalogClient.DownloadVerifiedAsync(
                assetUrl, SecureDownload.Sha256Hex(payload), 1024, asset, CancellationToken.None));
            Check(
                matchOutcome == served && asset.Sends == 2,
                "WITNESS a catalog asset whose SHA-256 matches is returned whole (" + matchOutcome + ")",
                ref failures,
                output);

            CheckCatalogButtonTransport(assetUrl, payload, ref failures, output);

            // ---- N-catalog-insight-04: the production handler answers an authenticating proxy, and since N-audit-1106-387
            // (revised 2026-11-28) only when the call opts in: the host's own Check, Install and Update buttons ----
            HttpClientHandler unprompted = SecureDownload.CreateHandler(false);
            HttpClientHandler asked = SecureDownload.CreateHandler(true);
            try
            {
                Check(
                    ReferenceEquals(asked.DefaultProxyCredentials, CredentialCache.DefaultCredentials) &&
                    !asked.UseDefaultCredentials && asked.Credentials == null && !unprompted.UseDefaultCredentials &&
                    unprompted.Credentials == null && asked.UseProxy && asked.Proxy == null,
                    "the production handler answers a proxy's 407 with the user's default credentials when the call opts in, " +
                        "offered to the system proxy only and never to the server",
                    ref failures,
                    output);
                Check(
                    unprompted.DefaultProxyCredentials == null,
                    "proxy sign-in: a call that does not opt in (a launch check, a pane as it opens, an ordinary module call) sends no " +
                        "credentials (N-audit-1106-387)",
                    ref failures,
                    output);
                Check(
                    !asked.AllowAutoRedirect && !asked.UseCookies && !unprompted.AllowAutoRedirect && !unprompted.UseCookies,
                    "WITNESS the production handler still follows no redirect and keeps no cookies",
                    ref failures,
                    output);
            }
            finally
            {
                unprompted.Dispose();
                asked.Dispose();
            }

            // A proxy's 407 on a call that did not opt in is said as the sign-in it did not send: the host's panes name the
            // button that sends it, and an ordinary module call gets the reason in the exception's
            // own words. The same 407 on a call that opted in is the ordinary answered failure (WITNESS).
            var signInProxy = new ScriptedHandler(delegate { return new HttpResponseMessage(HttpStatusCode.ProxyAuthenticationRequired); });
            Exception onItsOwn = FailureOf(DownloadThrough(signInProxy, 1024, SecureDownload.CatalogLimits));
            Exception onAPress = FailureOf(SecureDownload.DownloadBytesAsync(
                new Uri("https://example.invalid/reliability"), 1024, SecureDownload.CatalogLimits, signInProxy, true, CancellationToken.None));
            DateTime proxyAt = new DateTime(2026, 11, 28, 9, 5, 0);
            string ownLine = CatalogText.FetchFailed(onItsOwn, proxyAt, "Check for modules online");
            string pressLine = CatalogText.FetchFailed(onAPress, proxyAt, "Check for modules online");
            Check(
                onItsOwn is ProxySignInWithheldException &&
                ownLine.EndsWith(": a proxy on this network asks for your Windows sign-in, which the app sends only when you " +
                                 "ask. Press “Check for modules online” to send it.", StringComparison.Ordinal),
                "proxy sign-in: a proxy's 407 on a download the app started on its own is said as a sign-in only a press " +
                    "sends, naming the button (" + ownLine + ")",
                ref failures,
                output);
            Check(
                onItsOwn != null && onItsOwn.Message == "A proxy on this network asks for a Windows sign-in, which this download does " +
                    "not send: the app sends it only from catalog buttons that explicitly request it",
                "proxy sign-in: a module's download behind such a proxy is told why in the exception's own words (" +
                    (onItsOwn == null ? "none" : onItsOwn.Message) + ")",
                ref failures,
                output);
            Check(
                onAPress is HttpRequestException && !(onAPress is ProxySignInWithheldException) &&
                pressLine.IndexOf("Windows sign-in", StringComparison.Ordinal) < 0,
                "WITNESS the same 407 on a press, which sent the sign-in, is the ordinary answered failure (" + pressLine + ")",
                ref failures,
                output);
        }

        private static void CheckCatalogButtonTransport(string allowedUrl, byte[] payload, ref int failures, TextWriter output)
        {
            var catalog = new RemoteCatalog();
            string hash = SecureDownload.Sha256Hex(payload);
            foreach (string id in new[] { "good", "hash", "url", "length" })
                catalog.Packs.Add(new CatalogPack { Id = id, Name = id,
                    Url = id == "url" ? "https://example.invalid/fixture" : allowedUrl + "/" + id,
                    Sha256 = id == "hash" ? new string('a', 64) : hash });
            var flags = new List<bool>();
            var assetFlags = new List<bool>();
            var host = new Plugins.CompanionHost(async (optIn, token) =>
            {
                await RemoteCatalogClient.FetchSharedBytesAsync(optIn, token, (policy, ct) =>
                {
                    flags.Add(policy);
                    return Task.FromResult(new byte[0]);
                });
                return catalog;
            }, (url, digest, limit, optIn, token) =>
            {
                assetFlags.Add(optIn);
                var wire = new ScriptedHandler(send => Answer(HttpStatusCode.OK, new MemoryStream(payload),
                    url.EndsWith("/length", StringComparison.Ordinal) ? limit + 1L : payload.Length));
                return RemoteCatalogClient.DownloadVerifiedAsync(url, digest, limit, wire, optIn, token);
            });
            var pane = new Modules.OptionsPane();
            var action = new Modules.PaneAction();
            var results = new Dictionary<string, string>();
            var ids = new[] { "missing", "url", "hash", "length", "good" };
            host.BeginModuleInit("fixture");
            host.AddOptionsPane(pane);
            host.BindSelectedDownloads<Plugins.PaneCatalogFixture.Batch>(action, Modules.CatalogKinds.Pack,
                selection => new Plugins.PaneCatalogFixture.Batch(), (batch, id, bytes, error) =>
                {
                    results.Add(id, error == null && bytes != null && SecureDownload.Sha256Hex(bytes) == hash
                        ? "verified" : bytes == null && error != null ? error.Message : "unexpected");
                    return Task.CompletedTask;
                }, batch => Task.FromResult("done"));
            host.EndModuleInit();
            RemoteCatalogClient.InvalidateShared();
            try
            {
                host.CatalogClickFor(pane, action, () => ids, CancellationToken.None).RunAsync().GetAwaiter().GetResult();
                host.FetchCatalogListingAsync(Modules.CatalogKinds.Pack).GetAwaiter().GetResult();
                bool warm = flags.Count == 1 && flags[0];
                RemoteCatalogClient.InvalidateShared();
                host.DownloadCatalogItemAsync(Modules.CatalogKinds.Pack, "good").GetAwaiter().GetResult();
                Check(warm && flags.Count == 2 && !flags[1] && string.Join(",", assetFlags) == "True,True,True,True,False",
                    "catalog button transport: cold catalog and assets opt in, a warm read sends nothing and a later ordinary download withholds", ref failures, output);
                Check(results["good"] == "verified" && results["missing"].Contains("No catalog pack"),
                    "catalog button transport: a listed fixture reaches the receiver and a missing id returns no bytes", ref failures, output);
                Check(results["url"].StartsWith("Asset URL is invalid", StringComparison.Ordinal),
                    "catalog button transport: an out-of-repository URL returns no bytes", ref failures, output);
                Check(results["hash"].Contains("SHA-256 verification"),
                    "catalog button transport: a wrong hash returns no bytes", ref failures, output);
                Check(results["length"] != "verified" && results["length"] != "unexpected" && results["length"] != results["hash"],
                    "catalog button transport: an excessive declared size returns no bytes", ref failures, output);
            }
            finally { RemoteCatalogClient.InvalidateShared(); }
        }

        /// <summary>The exception a download ended with, waited for at most five seconds; null when it completed.</summary>
        private static Exception FailureOf(Task<byte[]> download)
        {
            try
            {
                if (!download.Wait(TimeSpan.FromSeconds(5))) return new TimeoutException("the download did not end within 5 s");
                return null;
            }
            catch (AggregateException ended)
            {
                return ended.InnerException;
            }
        }

        private static Task<byte[]> DownloadThrough(
            HttpMessageHandler handler,
            int maximumBytes,
            SecureDownload.DownloadLimits limits)
        {
            return SecureDownload.DownloadBytesAsync(
                new Uri("https://example.invalid/reliability"), maximumBytes, limits, handler, CancellationToken.None);
        }

        /// <summary>How one download ended, waited for at most five seconds: "completed N bytes", "timed out:
        /// reason", "threw Type: message", or that it did not end.</summary>
        private static string DownloadOutcome(Task<byte[]> download)
        {
            try
            {
                if (!download.Wait(TimeSpan.FromSeconds(5))) return "did not end within 5 s";
                return "completed " + download.Result.Length.ToString(CultureInfo.InvariantCulture) + " bytes";
            }
            catch (AggregateException ex)
            {
                Exception inner = ex;
                while (inner is AggregateException && inner.InnerException != null) inner = inner.InnerException;
                return (inner is TimeoutException ? "timed out: " : "threw " + inner.GetType().Name + ": ") + inner.Message;
            }
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, Stream body, long declaredLength)
        {
            var content = new StreamContent(body);
            if (declaredLength >= 0) content.Headers.ContentLength = declaredLength;
            return new HttpResponseMessage(status) { Content = content };
        }

        private static void CheckRestartLifecycle(
            ref int failures,
            TextWriter output)
        {
            CheckRestartRequests(ref failures, output);
            CheckPokeArbitration(ref failures, output);
        }

        internal static void CheckRestartRequests(ref int failures, TextWriter output)
        {
            var events = new List<string>();
            Program.RequestRestart("Modules");
            Program.CompleteInstanceLifecycle(
                new CallbackDisposable(delegate
                {
                    events.Add(Program.RestartReopenPaneForSelfTest == "Modules" ? "lease before claim" : "lease after claim");
                }),
                delegate(string pane) { events.Add("launch " + pane); });
            Check(
                events.Count == 2 && events[0] == "lease before claim" && events[1] == "launch Modules",
                "restart launches only after the instance lease is released",
                ref failures,
                output);

            bool launchedWithoutRequest = false;
            Program.CompleteInstanceLifecycle(
                new CallbackDisposable(delegate { }),
                delegate { launchedWithoutRequest = true; });
            Check(
                !launchedWithoutRequest,
                "restart lifecycle does not launch without a request",
                ref failures,
                output);

            bool requestedAfterFailedSave = false;
            bool saveAccepted = Program.TryRequestRestartAfterSave(
                delegate { return false; },
                delegate { requestedAfterFailedSave = true; Program.RequestRestart(); });
            bool launchedAfterFailedSave = false;
            Program.CompleteInstanceLifecycle(
                new CallbackDisposable(delegate { }),
                delegate { launchedAfterFailedSave = true; });
            Check(
                !saveAccepted &&
                !requestedAfterFailedSave &&
                !launchedAfterFailedSave,
                "failed persistence neither requests nor launches a restart",
                ref failures,
                output);

            // S6: a module install/uninstall restart carries the pane to reopen on relaunch.
            Program.RequestRestart("Modules");
            Check(
                Program.RestartReopenPaneForSelfTest == "Modules",
                "restart request carries the reopen-pane payload",
                ref failures,
                output);
            Program.RequestRestart();
            Check(
                Program.RestartReopenPaneForSelfTest == null,
                "a plain restart request clears any previous reopen-pane payload",
                ref failures,
                output);
        }

        /// <summary>
        /// The poke-1 responder chain: highest priority wins by default, a declining responder falls through
        /// to the next, an explicit "Trigger Speech" choice restricts the offer to exactly that module (and
        /// stays silent if it declines rather than falling back), and disposal unregisters.
        /// </summary>
        private static void CheckPokeArbitration(ref int failures, TextWriter output)
        {
            var host = new DesktopAICompanion.Plugins.CompanionHost(null);
            var calls = new List<string>();

            bool fortunesSpeaks = true, brainSpeaks = true;
            IDisposable fortunes = host.RegisterPokeResponder("fortunes", 0,
                delegate { calls.Add("fortunes"); return fortunesSpeaks; });
            IDisposable brain = host.RegisterPokeResponder("aibrain", 10,
                delegate { calls.Add("aibrain"); return brainSpeaks; });

            Check(
                host.PokeResponderModuleIds.Count == 2 &&
                host.PokeResponderModuleIds[0] == "aibrain" &&
                host.PokeResponderModuleIds[1] == "fortunes",
                "poke responders are listed highest-priority first",
                ref failures,
                output);

            // An explicit choice offers ONLY that module, whatever the priority order says.
            calls.Clear();
            bool handledFortunes = host.RaisePokeReactionFor(null, "fortunes");
            Check(
                handledFortunes && calls.Count == 1 && calls[0] == "fortunes",
                "an explicit trigger-speech choice offers only that module",
                ref failures,
                output);

            // ...and when that one declines, nothing else speaks (a choice is a restriction).
            calls.Clear();
            fortunesSpeaks = false;
            bool handledDeclined = host.RaisePokeReactionFor(null, "fortunes");
            Check(
                !handledDeclined && calls.Count == 1 && calls[0] == "fortunes",
                "a declining chosen module does not fall through to another module",
                ref failures,
                output);
            fortunesSpeaks = true;

            // An unknown module id (uninstalled since the choice was saved) simply stays silent.
            calls.Clear();
            Check(
                !host.RaisePokeReactionFor(null, "not-installed") && calls.Count == 0,
                "an unresolvable trigger-speech choice speaks nothing",
                ref failures,
                output);

            // Default (random) reaches exactly one speaker when every responder accepts.
            calls.Clear();
            Check(
                host.RaisePokeReactionFor(null, "") && calls.Count == 1,
                "the default random pick stops at the first responder that speaks",
                ref failures,
                output);

            // Default with everyone declining: all are offered, result is silence.
            calls.Clear();
            fortunesSpeaks = false;
            brainSpeaks = false;
            bool handledNone = host.RaisePokeReactionFor(null, "");
            Check(
                !handledNone && calls.Count == 2,
                "the default random pick offers every responder before giving up",
                ref failures,
                output);
            fortunesSpeaks = true;
            brainSpeaks = true;

            // Disposal unregisters, so an uninstalled module is no longer offered or listed.
            fortunes.Dispose();
            brain.Dispose();
            calls.Clear();
            Check(
                host.PokeResponderModuleIds.Count == 0 && !host.RaisePokeReactionFor(null, "") && calls.Count == 0,
                "disposing a poke responder unregisters it",
                ref failures,
                output);
        }

        private static bool Throws<T>(Action action) where T : Exception
        {
            try
            {
                action();
                return false;
            }
            catch (T)
            {
                return true;
            }
        }

        private sealed class BlockingHeadersHandler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken)
                    .ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }

        private sealed class CancellationIgnoringHeadersHandler
            : HttpMessageHandler
        {
            private readonly TaskCompletionSource<HttpResponseMessage> _pending =
                new TaskCompletionSource<HttpResponseMessage>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            private DisposalTrackingContent _content;

            public bool ResponseContentDisposed
            {
                get { return _content != null && _content.IsDisposed; }
            }

            public void CompleteResponse()
            {
                _content = new DisposalTrackingContent();
                _pending.TrySetResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = _content
                    });
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                // Deliberately ignore cancellation until the test releases the response.
                return _pending.Task;
            }
        }

        private sealed class DisposalTrackingContent : HttpContent
        {
            public bool IsDisposed { get; private set; }

            protected override Task SerializeToStreamAsync(
                Stream stream,
                TransportContext context)
            {
                return Task.CompletedTask;
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return true;
            }

            protected override void Dispose(bool disposing)
            {
                IsDisposed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class BlockingBodyHandler : HttpMessageHandler
        {
            private BlockingReadStream _stream;

            public bool StreamDisposed
            {
                get { return _stream != null && _stream.IsDisposed; }
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                _stream = new BlockingReadStream();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(_stream)
                });
            }
        }

        private sealed class BlockingReadAsStreamHandler : HttpMessageHandler
        {
            private BlockingReadAsStreamContent _content;

            public bool ContentDisposed
            {
                get { return _content != null && _content.IsDisposed; }
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                _content = new BlockingReadAsStreamContent();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = _content
                });
            }
        }

        private sealed class BlockingReadAsStreamContent : HttpContent
        {
            private readonly TaskCompletionSource<Stream> _pending =
                new TaskCompletionSource<Stream>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

            public bool IsDisposed { get; private set; }

            protected override Task<Stream> CreateContentReadStreamAsync()
            {
                // .NET Framework exposes no cancellation token for this operation.
                return _pending.Task;
            }

            protected override Task SerializeToStreamAsync(
                Stream stream,
                TransportContext context)
            {
                return Task.FromException(
                    new NotSupportedException("Serialization is not used by this test."));
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                IsDisposed = true;
                if (disposing)
                    _pending.TrySetException(
                        new ObjectDisposedException("BlockingReadAsStreamContent"));
                base.Dispose(disposing);
            }
        }

        private sealed class BlockingReadStream : Stream
        {
            private readonly TaskCompletionSource<int> _pending =
                new TaskCompletionSource<int>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

            public bool IsDisposed { get; private set; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position
            {
                get { throw new NotSupportedException(); }
                set { throw new NotSupportedException(); }
            }

            public override void Flush()
            {
            }

            public override int Read(
                byte[] buffer,
                int offset,
                int count)
            {
                throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken)
            {
                // Deliberately ignore cancellation to reproduce .NET Framework transport streams
                // that leave ReadAsync pending after the supplied token has been canceled.
                return _pending.Task;
            }

            protected override void Dispose(bool disposing)
            {
                IsDisposed = true;
                if (disposing)
                    _pending.TrySetException(
                        new ObjectDisposedException("BlockingReadStream"));
                base.Dispose(disposing);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        /// <summary>A handler that answers each send through a script given its 1-based number, counting sends.
        /// A script that throws is a send that failed before any response, the way a DNS, TLS or reset failure
        /// reaches HttpClient.</summary>
        private sealed class ScriptedHandler : HttpMessageHandler
        {
            private readonly Func<int, HttpResponseMessage> _answer;
            private int _sends;

            public ScriptedHandler(Func<int, HttpResponseMessage> answer)
            {
                _answer = answer;
            }

            public int Sends
            {
                get { return Volatile.Read(ref _sends); }
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                int send = Interlocked.Increment(ref _sends);
                try
                {
                    return Task.FromResult(_answer(send));
                }
                catch (Exception ex)
                {
                    return Task.FromException<HttpResponseMessage>(ex);
                }
            }
        }

        /// <summary>What a <see cref="PacedStream"/> does once its chunks are delivered.</summary>
        private enum PaceEnd
        {
            End,
            Stall,
            Fail
        }

        /// <summary>
        /// A response body that delivers <c>chunks</c> reads of <c>chunkBytes</c>, each after a pause of
        /// <c>pauseMs</c>: a slow link. Then it ends, fails as a reset connection would, or stalls: the read
        /// stays pending and ignores cancellation, as <see cref="BlockingReadStream"/>'s does, until disposal.
        /// </summary>
        private sealed class PacedStream : Stream
        {
            private readonly int _chunkBytes;
            private readonly int _chunks;
            private readonly int _pauseMs;
            private readonly PaceEnd _end;
            private readonly TaskCompletionSource<int> _stalled =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _delivered;

            public PacedStream(int chunkBytes, int chunks, int pauseMs, PaceEnd end)
            {
                _chunkBytes = chunkBytes;
                _chunks = chunks;
                _pauseMs = pauseMs;
                _end = end;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position
            {
                get { throw new NotSupportedException(); }
                set { throw new NotSupportedException(); }
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override async Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken)
            {
                if (_delivered >= _chunks)
                {
                    if (_end == PaceEnd.Stall) return await _stalled.Task.ConfigureAwait(false);
                    if (_end == PaceEnd.Fail) throw new IOException("The connection was reset after the body began.");
                    return 0;
                }
                if (_pauseMs > 0) await Task.Delay(_pauseMs, cancellationToken).ConfigureAwait(false);
                int delivered = Math.Min(count, _chunkBytes);
                for (int i = 0; i < delivered; i++) buffer[offset + i] = (byte)'x';
                _delivered++;
                return delivered;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _stalled.TrySetException(new ObjectDisposedException("PacedStream"));
                base.Dispose(disposing);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        private sealed class CallbackDisposable : IDisposable
        {
            private Action _callback;

            public CallbackDisposable(Action callback)
            {
                _callback = callback;
            }

            public void Dispose()
            {
                Action callback = Interlocked.Exchange(ref _callback, null);
                if (callback != null) callback();
            }
        }

        private static void CheckExpression(
            string expression,
            int expected,
            ref int failures,
            TextWriter output)
        {
            int actual;
            try
            {
                actual = SafeExpression.Evaluate(expression, delegate(string name)
                {
                    if (name == "screenW") return 100.0;
                    if (name == "imageW") return 20.0;
                    return 17.0;
                });
            }
            catch (Exception ex)
            {
                Check(false, "expression " + expression + " threw " + ex.Message,
                    ref failures, output);
                return;
            }
            Check(actual == expected, "expression: " + expression, ref failures, output);
        }

        private static void Check(
            bool condition,
            string name,
            ref int failures,
            TextWriter output)
        {
            if (condition)
            {
                output.WriteLine("[PASS] " + name);
            }
            else
            {
                failures++;
                output.WriteLine("[FAIL] " + name);
            }
        }

        private static string FormatError(string error)
        {
            return string.IsNullOrWhiteSpace(error) ? "" : " (" + error + ")";
        }
    }
}
