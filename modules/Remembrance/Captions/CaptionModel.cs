using System;
using System.Collections.Generic;

namespace DesktopAICompanion.RemembranceModule.CaptionReader
{
    /// <summary>
    /// Where live captions come from (N-remembrance-captions-01, lane bl/f): one read of what is on screen now. The shipped
    /// source is <see cref="TeamsCaptionSource"/>, which reads Microsoft Teams' captions region through UI Automation; the
    /// self-test hands the module a scripted fake through RemembranceModule.CaptionSourceForDiagnostics.
    ///
    /// CALLED ON A POOL THREAD, NEVER THE UI THREAD, and never twice at once (the module's single-flight gate). It must not
    /// throw: a failure is a read of kind <see cref="CaptionReadKind.Unreadable"/> carrying the exception's TYPE name, so a
    /// broken read becomes the "captions not readable" outcome the user is shown, never an empty captions file.
    /// </summary>
    internal interface ICaptionSource
    {
        CaptionRead Read();
    }

    /// <summary>What one read found.</summary>
    internal enum CaptionReadKind
    {
        /// <summary>The captions region was found and parsed. Zero lines is still this: captions on, nobody talking.</summary>
        Lines,
        /// <summary>Teams' windows are there, and no captions region is: captions are off, or the window has changed so
        /// much that even the region no longer matches.</summary>
        NoneShowing,
        /// <summary>No Teams window at all.</summary>
        NoClient,
        /// <summary>The region is there and cannot be read, or the read itself failed. <see cref="CaptionRead.Why"/> says
        /// which, in metadata only.</summary>
        Unreadable,
    }

    /// <summary>One caption line as it stands on screen. <see cref="Key"/> is the element's UI Automation RuntimeId, when
    /// the source has one: the same line on the next read keeps it while its text is corrected in place.</summary>
    internal sealed class CaptionLine
    {
        public readonly string Key;
        public readonly string Speaker;
        public readonly string Text;

        public CaptionLine(string key, string speaker, string text)
        {
            Key = key ?? "";
            Speaker = (speaker ?? "").Trim();
            Text = text ?? "";
        }
    }

    /// <summary>One read. <see cref="Why"/> and <see cref="Profile"/> are METADATA (a reason code, an exception type name,
    /// a profile's name): they reach the diagnostic log, which never carries a caption, a speaker or a window title.</summary>
    internal sealed class CaptionRead
    {
        private static readonly CaptionLine[] NoLines = new CaptionLine[0];

        public CaptionReadKind Kind { get; private set; }
        public IReadOnlyList<CaptionLine> Lines { get; private set; }
        public string Why { get; private set; }
        public string Profile { get; private set; }

        private CaptionRead(CaptionReadKind kind, IReadOnlyList<CaptionLine> lines, string why, string profile)
        {
            Kind = kind;
            Lines = lines ?? NoLines;
            Why = why ?? "";
            Profile = profile ?? "";
        }

        public static CaptionRead Showing(IReadOnlyList<CaptionLine> lines, string profile)
        {
            return new CaptionRead(CaptionReadKind.Lines, lines, "", profile);
        }

        public static CaptionRead NoneShowing() { return new CaptionRead(CaptionReadKind.NoneShowing, null, "", ""); }

        public static CaptionRead NoClient() { return new CaptionRead(CaptionReadKind.NoClient, null, "", ""); }

        /// <summary>No Teams window, with the reason: "" when no Teams process runs, <see cref="NoWindowWhy"/> when one runs
        /// and owns no window UI Automation can see. The second is not "Teams is not running", and is never said as it.</summary>
        public static CaptionRead NoClient(string why) { return new CaptionRead(CaptionReadKind.NoClient, null, why, ""); }

        /// <summary>A region that would not parse ("layout"), more than one region or profiles that disagree ("ambiguous"), a
        /// read still running at its bound ("stalled"), a failure (the exception's type name), or no profile at all ("no
        /// profile").</summary>
        public static CaptionRead Unreadable(string why, string profile)
        {
            return new CaptionRead(CaptionReadKind.Unreadable, null, why, profile);
        }

        /// <summary>The reason a stalled read gives; the module makes one when a read is still running at its bound.</summary>
        public const string StalledWhy = "stalled";
        /// <summary>The reason a source with no layout profile gives: it has nothing it may safely read.</summary>
        public const string NoProfileWhy = "no profile";
        /// <summary>The reason a region that would not parse gives.</summary>
        public const string LayoutWhy = "layout";
        /// <summary>The reason a read gives when more than one region matches, in one window or across windows, or when the
        /// profiles that found one region do not parse it alike: which one holds the captions cannot be told, so none is
        /// read.</summary>
        public const string AmbiguousWhy = "ambiguous";
        /// <summary>The reason a read gives when Teams runs and has no window UI Automation can see.</summary>
        public const string NoWindowWhy = "no window";
    }

    /// <summary>The captions outcome the pane, the Status line and the captions file describe.</summary>
    internal enum CaptionState
    {
        /// <summary>Reading has started and no read has decided anything yet.</summary>
        Starting,
        /// <summary>Reading Teams' captions (zero lines included: captions on, nobody talking).</summary>
        Reading,
        /// <summary>No captions region, and none has been seen in this recording yet: most likely captions are not on.</summary>
        Waiting,
        /// <summary>No captions region after one was read: most likely the captions pane was closed, though a missing
        /// region cannot prove it. A gap.</summary>
        NotShowing,
        /// <summary>No Teams window. A gap.</summary>
        NoTeams,
        /// <summary>No captions region, and Teams is not holding the microphone. Reported as both findings, never as "not in
        /// a call": a listener can be in a meeting without Teams holding the microphone. A gap.</summary>
        NotInCall,
        /// <summary>A Teams process runs and owns no window UI Automation can see. A gap.</summary>
        NoWindow,
        /// <summary>The region is there and does not match the layout Remembrance knows, there is no layout to match, or
        /// reads keep failing; <see cref="CaptionRead.Why"/> says which, and each is worded for what it established. A gap.</summary>
        NotReadable,
        /// <summary>A read has been running past its bound: Teams is not answering. A gap.</summary>
        Stalled,
        /// <summary>Reading was turned off during the recording.</summary>
        Off,
    }
}
