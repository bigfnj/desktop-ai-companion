using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DesktopAICompanion.Shimeji
{
    /// <summary>The folder comparisons and share diagnostics for one proposed trace. The caller
    /// supplies the written and resolved spellings that Windows returned for each path.</summary>
    internal sealed class ParityTracePaths
    {
        private readonly string[] _trace;
        private readonly Func<string, string[]> _spellings;
        private readonly List<string> _inputShares = new List<string>();

        internal ParityTracePaths(string tracePath, Func<string, string[]> spellings)
        {
            _spellings = spellings;
            _trace = spellings(tracePath);
        }

        internal bool HasTrace { get { return _trace != null; } }

        internal string Overlap(string input, string role)
        {
            string[] spellings = _spellings(input);
            if (spellings == null) return null;
            string share = ShareOf(spellings);
            if (share != null)
            {
                string note = role + input + " resolves to the share " + share;
                if (!_inputShares.Contains(note)) _inputShares.Add(note);
            }
            foreach (string trace in _trace)
                foreach (string folder in spellings)
                {
                    string under = folder[folder.Length - 1] == Path.DirectorySeparatorChar ? folder : folder + Path.DirectorySeparatorChar;
                    if (trace.StartsWith(under, StringComparison.OrdinalIgnoreCase)) return "inside " + role + input;
                }
            return null;
        }

        internal void WriteShareNotes(TextWriter log)
        {
            string traceShare = ShareOf(_trace);
            if (traceShare != null)
                log.WriteLine("DEGRADED: parity run: the trace path resolves to the share " + traceShare + ", so it is compared with the input"
                    + " folders as a share only: an input folder reached through a share that leads back to this machine (a loopback"
                    + " name, or a drive mapped to one) is not seen as the folder it is");
            foreach (string input in _inputShares)
                log.WriteLine("DEGRADED: parity run: " + input + ". A local trace path into the same folder can have a different spelling.");
        }

        private static string ShareOf(string[] spellings)
        {
            // Prefer the resolved name so a drive mapped to a share identifies its network spelling.
            if (spellings == null) return null;
            for (int i = spellings.Length - 1; i >= 0; i--)
            {
                string path = spellings[i];
                if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
                    return path;
                if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
                    return path;
            }
            return null;
        }

        /// <summary>Give CreateFileW the long form even when the apphost has no longPathAware
        /// manifest. The caller has already normalized the path with Path.GetFullPath.</summary>
        internal static string LongPathForm(string full)
        {
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
            if (full.StartsWith(@"\\.\", StringComparison.Ordinal)) return @"\\?\" + full.Substring(4);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full.Substring(2);
            return @"\\?\" + full;
        }

        internal static string FinalName(StringBuilder buffer, int written)
        {
            if (written <= 0 || written > buffer.Capacity) return null;
            string name = buffer.ToString(0, written);
            if (name.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + name.Substring(8);
            if (name.StartsWith(@"\\?\", StringComparison.Ordinal)) return name.Substring(4);
            return name;
        }
    }
}
