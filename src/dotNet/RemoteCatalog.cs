using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopAICompanion.Ai;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion
{
    internal sealed class CatalogCompanion
    {
        public string Id;
        public string Name;
        public string Author;
        public string Url;
        public string Sha256;
        public int Bytes;
        // What the pet CONTAINS, so a not-yet-downloaded card can say more than its size. Counted by
        // New-ContentCatalog with the same two patterns CompanionsPaneControl.GetStats uses on an installed
        // pet, so the two cards never disagree about the same companion. Zero means an older catalog that
        // predates these fields, and the card then shows the size line alone as it always did.
        public int Animations;
        public int Sounds;

        /// <summary>
        /// The entry's optional tick variant (N-shipped-shimeji-tick-01), or null when it has none or this build refused
        /// it. Url, Sha256 and Bytes above stay the CLASSIC file, which is what every app released before the variant
        /// installs: those apps read an entry by its known keys and ignore "tick" whatever it holds (shown on the
        /// released 1.11.0, 1.11.2 and 1.12.0 builds; the register's bl/c entry). A host installs the variant only at
        /// or above its floor, through <see cref="CatalogTickInstall.Choose"/>.
        /// </summary>
        public CatalogTickVariant Tick;
    }

    /// <summary>One member of a tick variant: its exact member key (the image-set name the pack's documents use for
    /// it) and the file that holds it.</summary>
    internal sealed class CatalogTickMember
    {
        public string Key;
        public string Url;
        public string Sha256;
        public int Bytes;
    }

    /// <summary>
    /// A companion's tick-runtime version: a pack of one or more member documents, offered beside the classic file to
    /// hosts at or above <see cref="MinHostVersion"/>. Every member's header must declare <see cref="PackId"/> and its own
    /// key, and the <see cref="MainKey"/> member must be the pack's main member; the install checks all three on the
    /// downloaded bytes, because the catalog can only say what the files should be.
    /// </summary>
    internal sealed class CatalogTickVariant
    {
        public string MinHostVersion;
        public string PackId;
        public string MainKey;
        /// <summary>Counts over the main member, made with the classic counts' patterns; 0 when the catalog gave none.</summary>
        public int Animations;
        public int Sounds;
        public readonly List<CatalogTickMember> Members = new List<CatalogTickMember>();

        /// <summary>The main member, or null (never, once the parser accepted the variant).</summary>
        public CatalogTickMember Main
        {
            get
            {
                foreach (CatalogTickMember member in Members)
                    if (member != null && string.Equals(member.Key, MainKey, StringComparison.Ordinal)) return member;
                return null;
            }
        }

        /// <summary>What installing the variant downloads, every member together.</summary>
        public long TotalBytes
        {
            get
            {
                long total = 0;
                foreach (CatalogTickMember member in Members) if (member != null) total += member.Bytes;
                return total;
            }
        }
    }

    internal sealed class CatalogPack
    {
        public string Id;
        public string Name;
        public string Group;        // collection this pack belongs to (for grouped browsing); may be empty
        public string Description;
        public string License;
        public string Url;
        public string Sha256;
        public int Bytes;
        public int Count;
        public int DataSchema;
    }

    /// <summary>A plugin module offered for install from the catalog. <see cref="Permissions"/> mirrors
    /// the module's own declared <c>ModuleInfo.Permissions</c> so the install prompt can show what a
    /// module will be able to do BEFORE its code is ever downloaded or run.</summary>
    internal sealed class CatalogModule
    {
        public string Id;
        public string Name;
        public string Description;
        public string Version;
        public string Url;
        public string Sha256;
        public int Bytes;
        public ModulePermissions Permissions;

        /// <summary>How many names in the entry's permissions this host does not know, dropped from <see cref="Permissions"/>
        /// (N-audit-1201-F-C09). The floor policy lets a module declaring a flag newer than this host leave its MinHostVersion
        /// below it (docs/VERSIONING.md section 3), so the module loads here; the pane says it asks for this many more
        /// permissions than it can name, on the install row and in the update and reinstall questions.</summary>
        public int UnknownPermissions;

        /// <summary>The host version this module refuses to run below, straight from its own
        /// <c>ModuleInfo.MinHostVersion</c>. Empty when the catalog predates the field, which is a
        /// supported state: an empty requirement is satisfied by every host, so an old catalog behaves
        /// exactly as it did before.</summary>
        public string MinHostVersion;
    }

    internal sealed class RemoteCatalog
    {
        public readonly List<CatalogCompanion> Pets = new List<CatalogCompanion>();
        public readonly List<CatalogPack> Packs = new List<CatalogPack>();
        public readonly List<CatalogModule> Modules = new List<CatalogModule>();

        /// <summary>
        /// The entries this build REFUSED, each with the rule it broke, in catalog order. A refused entry is in
        /// none of the three lists above, so it is never offered, and the rest of the catalog stays usable
        /// (feature/catalog-insight; the decision is under that heading in docs/DESIGN-REGISTER.md).
        /// </summary>
        public readonly List<CatalogRejection> Rejected = new List<CatalogRejection>();

        /// <summary>
        /// The tick variants this build refused, each on an entry it KEPT: the entry is in <see cref="Pets"/> with its
        /// classic file and no variant. Kept apart from <see cref="Rejected"/>, whose entries are offered nowhere, so a
        /// pane or a weekly check counting refusals is not told a companion is missing when it is offered
        /// (N-shipped-shimeji-tick-01). --catalog-parse-file fails on either list, so the gate refuses to publish one.
        /// </summary>
        public readonly List<CatalogRejection> VariantsRefused = new List<CatalogRejection>();

        /// <summary>How many offered entries carry an accepted tick variant: what --catalog-parse-file reports beside the
        /// entry counts, so a generator that stopped emitting variants shows in the line the gate prints.</summary>
        internal int TickVariantCount
        {
            get
            {
                int count = 0;
                foreach (CatalogCompanion pet in Pets) if (pet != null && pet.Tick != null) count++;
                return count;
            }
        }

        /// <summary>When this catalog was parsed, local time: the "read at" a pane shows beside a refusal.</summary>
        public readonly DateTime ReadAt = DateTime.Now;

        /// <summary>
        /// How many entries of one kind (<see cref="CatalogRejection.Module"/> and its siblings) were refused. A
        /// weekly check that looks at a kind with a refused entry did not see the whole answer, so it must not
        /// stamp itself done: a module whose entry was refused would otherwise not be offered for a week after the
        /// catalog was fixed (StartUp's pet and module checks ask this before they stamp).
        /// </summary>
        internal int RefusedCount(string kind)
        {
            return RefusedOf(kind).Count;
        }

        /// <summary>The refused entries of one kind, in catalog order: what a pane about that kind names.</summary>
        internal List<CatalogRejection> RefusedOf(string kind)
        {
            var found = new List<CatalogRejection>();
            foreach (CatalogRejection refused in Rejected)
                if (refused != null && string.Equals(refused.Kind, kind, StringComparison.Ordinal)) found.Add(refused);
            return found;
        }
    }

    /// <summary>
    /// One catalog entry this build refused and the rule it broke, in words a person can act on:
    /// <c>module "agentflow": description is 1049 characters, the limit is 1024</c>. The entry is named by its
    /// id when the id is usable, and by its position in its list when the id itself is the problem. Everything
    /// in <see cref="Rule"/> that came from the catalog has been through <see cref="CatalogText.Echo"/>, because
    /// the catalog is remote data and these words are shown in the app and written to the log.
    /// </summary>
    internal sealed class CatalogRejection
    {
        internal const string Companion = "companion";
        internal const string Pack = "pack";
        internal const string Module = "module";

        /// <summary><see cref="Companion"/>, <see cref="Pack"/> or <see cref="Module"/>.</summary>
        public string Kind;
        /// <summary>Zero-based position in its list; -1 when the whole list was refused.</summary>
        public int Index;
        /// <summary>The entry's id when that id passed its own rules, else "" and the position names it.</summary>
        public string Id;
        /// <summary>The rule broken, as a clause: "description is 1049 characters, the limit is 1024".</summary>
        public string Rule;
        /// <summary>The entry's name and version as the catalog gave them (sanitised, bounded), "" when it gave
        /// none: what the Modules pane's problem panel names beside the id ("AgentFlow 1.5.0"), and the version its
        /// row says is not offered. Never used to decide anything.</summary>
        public string Name = "";
        public string Version = "";
        /// <summary>The fixed category of <see cref="Rule"/>, set where the rule is chosen, never read back out of
        /// its words (a refused id is echoed into them, so they are partly the catalog's): the ONLY thing about the
        /// refusal a module is told (ICatalogListing, host 1.7.0; <see cref="CatalogForModules"/>). Module entries
        /// keep <see cref="CatalogRefusalReason.Other"/> for their own rules, since no module can browse them.</summary>
        public CatalogRefusalReason Category;

        public override string ToString()
        {
            if (Index < 0) return Kind + "s: " + Rule;
            return string.IsNullOrEmpty(Id)
                ? Kind + " entry " + (Index + 1).ToString(CultureInfo.InvariantCulture) + ": " + Rule
                : Kind + " \"" + Id + "\": " + Rule;
        }
    }

    /// <summary>
    /// The catalog was DOWNLOADED and this build refused all of it: not JSON, not UTF-8, a schema it does not
    /// read, past a bound that applies to the whole file. Kept apart from every other fetch failure so a pane
    /// can say "reached but could not be read, the catalog was published wrong" instead of "couldn't reach the
    /// catalog" (feature/catalog-insight). A type of its own (InvalidDataException, what Parse used to throw, is
    /// sealed); every caller of the fetch catches Exception, so none of them changes.
    /// </summary>
    internal sealed class CatalogRejectedException : Exception
    {
        internal CatalogRejectedException(string reason) : base(reason) { }
        internal CatalogRejectedException(string reason, Exception inner) : base(reason, inner) { }
    }

    /// <summary>
    /// A proxy asked for the Windows sign-in on a download the app started on its own, which sends none
    /// (N-audit-1106-387, owner decision (b)). Its own type, so a pane can name the button that sends it.
    /// </summary>
    internal sealed class ProxySignInWithheldException : System.Net.Http.HttpRequestException
    {
        internal ProxySignInWithheldException(System.Net.Http.HttpRequestException inner)
            : base("A proxy on this network asks for a Windows sign-in, which this download does not send: the app sends it only from " +
                   "catalog buttons that explicitly request it",
                   inner, System.Net.HttpStatusCode.ProxyAuthenticationRequired) { }
    }

    /// <summary>
    /// What the app says about the catalog: a failed fetch in its two cases' own words, the entries a read
    /// refused, the log line, and the sanitiser every echo of catalog content goes through. One place, so the
    /// Modules pane, the Companions pane and the log cannot word the same failure three ways.
    /// </summary>
    internal static class CatalogText
    {
        /// <summary>
        /// Untrusted text made safe to show: at most <paramref name="max"/> characters (then an ellipsis), with
        /// control, format (bidi overrides, zero-width), separator, private-use, unassigned and lone surrogate
        /// characters shown as '?', and a double quote as an apostrophe so an echoed value cannot close the
        /// quotes the message put round it.
        /// </summary>
        internal static string Echo(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var text = new StringBuilder();
            for (int i = 0; i < value.Length; i++)
            {
                if (text.Length >= max) { text.Append('…'); break; }
                char c = value[i];
                // A WELL-FORMED surrogate pair is one character to a reader (an emoji in a catalog name), judged by
                // its code point's category, so the hidden ones above the BMP (tag characters, plane 15 and 16
                // private use, unassigned) still read as '?'. Until N-audit-1106-243 every surrogate was replaced,
                // which made each emoji '??' although this summary promised to replace only lone ones. A kept pair
                // counts as two against the bound, the length the caller sized it by, and is never split by it.
                bool pair = char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]);
                UnicodeCategory category = pair ? CharUnicodeInfo.GetUnicodeCategory(value, i) : char.GetUnicodeCategory(c);
                if (char.IsControl(c) || category == UnicodeCategory.Format ||
                    category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator ||
                    category == UnicodeCategory.PrivateUse || category == UnicodeCategory.OtherNotAssigned ||
                    category == UnicodeCategory.Surrogate)
                    text.Append('?');
                else if (c == '"') text.Append('\'');
                else if (pair)
                {
                    if (text.Length + 2 > max) { text.Append('…'); break; }
                    text.Append(c).Append(value[i + 1]);
                }
                else text.Append(c);
                if (pair) i++;
            }
            return text.ToString();
        }

        /// <summary>"name is 129 characters, the limit is 128".</summary>
        internal static string TooLong(string field, int length, int limit)
        {
            return field + " is " + Number(length) + " characters, the limit is " + Number(limit);
        }

        /// <summary>"bytes is 0, it must be 1 to 104857600" ("is missing or 0" when 0 is below the range).</summary>
        internal static string OutOfRange(string field, int value, int minimum, int maximum)
        {
            return field + (value == 0 && minimum > 0 ? " is missing or 0" : " is " + Number(value)) +
                   ", it must be " + Number(minimum) + " to " + Number(maximum);
        }

        internal static string Number(long value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>True when the catalog was reached and this app refused it, as against never reached.</summary>
        internal static bool IsRefusal(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
                if (e is CatalogRejectedException) return true;
            return false;
        }

        /// <summary>
        /// The failure's own words, readable and bounded. A message that only points at its inner exception
        /// ("The SSL connection could not be established, see inner exception.", which is how a TLS failure
        /// reads) takes the inner one's words, so the pane says what was wrong with the certificate rather than
        /// where to look for it. Sanitised, because a server's reason phrase is in an HTTP status message.
        /// </summary>
        internal static string Reason(Exception ex)
        {
            if (ex == null) return "";
            string text = (ex.Message ?? "").Trim();
            Exception inner = ex.InnerException;
            for (int depth = 0; inner != null && depth < 3 &&
                 text.IndexOf("inner exception", StringComparison.OrdinalIgnoreCase) >= 0; depth++)
            {
                int pointer = text.IndexOf(", see inner exception", StringComparison.OrdinalIgnoreCase);
                string head = pointer >= 0 ? text.Substring(0, pointer) : text;
                text = head.TrimEnd('.', ' ') + ": " + (inner.Message ?? "").Trim();
                inner = inner.InnerException;
            }
            return Echo(text, 240).TrimEnd('.', ' ');
        }

        /// <summary>The diagnostic-log form: which case, the reason, and the exception type that carried it.</summary>
        internal static string ForLog(Exception ex)
        {
            return (IsRefusal(ex) ? "catalog refused: " : "catalog unreachable: ") + Reason(ex) +
                   " (" + (ex == null ? "no exception" : ex.GetType().Name) + ")";
        }

        /// <summary>
        /// The line for a fetch that failed, in the two cases' own words. It used to read "Couldn't reach the
        /// catalog" for both, including the catalog that was reached and REJECTED on 2026-10-06 (BUG-014), which
        /// sent every reader to their own connection for a fault in the published file.
        /// </summary>
        internal static string FetchFailed(Exception ex, DateTime when, string retryButton)
        {
            string at = when.ToString("t", CultureInfo.CurrentCulture);
            if (IsRefusal(ex))
                return "✗ The catalog was reached at " + at + " but could not be read: " + Reason(ex) + ". " +
                       "This is a fault in the published catalog, not in your install; try “" + retryButton +
                       "” again later.";
            // A PROXY ASKED FOR THE SIGN-IN a fetch the app started on its own does not send (N-audit-1106-387): the
            // button sends it, so it is named; "try again in a few minutes" would never get past that proxy.
            for (Exception e = ex; e != null; e = e.InnerException)
                if (e is ProxySignInWithheldException)
                    return "✗ Couldn't get the catalog at " + at + ": a proxy on this network asks for your Windows sign-in, " +
                           "which the app sends only when you ask. Press “" + retryButton + "” to send it.";
            // THE SERVER ANSWERED with an error status (a 429 rate limit, a 5xx, a 404): the connection works,
            // so "check your connection" would be the wrong advice. HttpRequestException carries the status
            // whenever EnsureSuccessStatusCode raised it.
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                var http = e as System.Net.Http.HttpRequestException;
                if (http != null && http.StatusCode.HasValue)
                    return "✗ Couldn't get the catalog at " + at + ": " + Reason(ex) + ". The server answered, so " +
                           "your connection is working; press “" + retryButton + "” again in a few minutes.";
            }
            return "✗ Couldn't reach the catalog at " + at + ": " + Reason(ex) + ". Check your connection, then " +
                   "press “" + retryButton + "” to try again.";
        }

        /// <summary>
        /// The note for a catalog that was read with entries refused: how many, which (up to
        /// <paramref name="shown"/>, the log carries all of them), and that the fault is the catalog's.
        /// "" when nothing was refused.
        /// </summary>
        internal static string Refused(IList<CatalogRejection> refused, DateTime when, string retryButton, int shown)
        {
            if (refused == null || refused.Count == 0) return "";
            int count = refused.Count;
            var text = new StringBuilder();
            text.Append("⚠ The catalog was read at ").Append(when.ToString("t", CultureInfo.CurrentCulture))
                .Append(", but ").Append(count == 1 ? "1 entry in it was" : Number(count) + " entries in it were")
                .Append(" published wrong and ").Append(count == 1 ? "is" : "are").Append(" not offered: ");
            int listed = Math.Min(count, Math.Max(1, shown));
            for (int i = 0; i < listed; i++)
            {
                if (i > 0) text.Append("; ");
                text.Append(refused[i]);
            }
            if (count > listed)
                text.Append("; and ").Append(Number(count - listed)).Append(" more, listed in the diagnostic log");
            text.Append(". This is a fault in the published catalog, not in your install, and the rest of it is offered as " +
                        "usual; press “").Append(retryButton).Append("” again later to pick ")
                .Append(count == 1 ? "it" : "them").Append(" up once the catalog is fixed.");
            return text.ToString();
        }

        /// <summary>The log line for a read with entries refused: every one of them, on one line.</summary>
        internal static string RefusedForLog(RemoteCatalog catalog)
        {
            var parts = new List<string>();
            if (catalog != null)
                foreach (CatalogRejection refused in catalog.Rejected) parts.Add(refused.ToString());
            return "catalog read with " + Number(parts.Count) + (parts.Count == 1 ? " entry" : " entries") +
                   " refused and not offered: " + string.Join("; ", parts.ToArray());
        }

        /// <summary>The log line for a read with tick variants refused: each entry is still offered, with its classic file
        /// (N-shipped-shimeji-tick-01), so this is a line apart from the refused-and-not-offered one.</summary>
        internal static string VariantsRefusedForLog(RemoteCatalog catalog)
        {
            var parts = new List<string>();
            if (catalog != null)
                foreach (CatalogRejection refused in catalog.VariantsRefused) parts.Add(refused.ToString());
            return "catalog read with " + Number(parts.Count) + (parts.Count == 1 ? " tick variant" : " tick variants") +
                   " refused, each entry offered with its classic file: " + string.Join("; ", parts.ToArray());
        }

        // ---- the Modules pane's problem panel (the owner's mockup M2, 2026-10-06) ----

        /// <summary>
        /// The panel for a fetch that failed: a title naming the case, then What failed (or Rule, for a catalog
        /// that was reached and refused), When, and What this means, whose last sentence says whose fault it is.
        /// <paramref name="occasion"/> finishes the When row: "when this pane opened".
        /// </summary>
        internal static CatalogProblem ProblemForFailure(Exception ex, DateTime when, string occasion)
        {
            var problem = new CatalogProblem();
            string whenText = WhenText(when, occasion);
            if (IsRefusal(ex))
            {
                problem.Title = "The module catalog was refused, so nothing can be installed or updated right now";
                problem.Add("Rule", Reason(ex));
                problem.Add("When", whenText);
                problem.Add("What this means", "Published wrong, not your install. Nothing on this PC needs fixing; " +
                                               "the next catalog publish clears it.");
                return problem;
            }
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                var http = e as System.Net.Http.HttpRequestException;
                if (http != null && http.StatusCode.HasValue)
                {
                    problem.Title = "Couldn't get the catalog";
                    problem.Add("What failed", Reason(ex));
                    problem.Add("When", whenText);
                    problem.Add("What this means", "GitHub answered with an error, so your connection works; not the " +
                                                   "catalog and not your install. Nothing was changed; updates are only " +
                                                   "unknown until it answers.");
                    return problem;
                }
            }
            problem.Title = "Couldn't reach the catalog";
            problem.Add("What failed", Reason(ex));
            problem.Add("When", whenText);
            problem.Add("What this means", "Your connection or GitHub, not the catalog and not your install. Nothing " +
                                           "was changed; updates are only unknown until it answers.");
            return problem;
        }

        /// <summary>
        /// The panel for a catalog that was read with entries refused (amber: the rest works), or null when
        /// <paramref name="refused"/> is empty. Each entry is named with its name and version when the catalog gave
        /// them, beside its rule; three are listed and the rest counted. <paramref name="installedVersion"/>
        /// answers the version of an installed module by id (null when not installed), so a single refused module
        /// entry can say what keeps running.
        /// </summary>
        internal static CatalogProblem ProblemForRefusals(IList<CatalogRejection> refused, DateTime when, string occasion,
            Func<string, string> installedVersion)
        {
            if (refused == null || refused.Count == 0) return null;
            var problem = new CatalogProblem { Warning = true };
            int count = refused.Count;
            problem.Title = count == 1
                ? "1 catalog entry was skipped; everything else works"
                : Number(count) + " catalog entries were skipped; everything else works";
            int listed = Math.Min(count, 3);
            for (int i = 0; i < listed; i++)
            {
                problem.Add("Entry", EntryText(refused[i]));
                problem.Add("Rule", refused[i].Rule);
            }
            if (count > listed)
                problem.Add("And", Number(count - listed) + " more, listed in the diagnostic log");
            problem.Add("When", WhenText(when, occasion));
            string meaning = "Published wrong, not your install. ";
            CatalogRejection only = count == 1 ? refused[0] : null;
            string running = only != null && !string.IsNullOrEmpty(only.Id) && installedVersion != null
                ? installedVersion(only.Id) : null;
            if (!string.IsNullOrEmpty(running))
                meaning += (only.Name.Length > 0 ? only.Name : only.Id) + " keeps running v" + running +
                           "; its update appears once the entry is fixed.";
            else if (only != null)
                meaning += "It is not offered until the entry is fixed; everything else in the catalog is.";
            else
                meaning += "These are not offered until their entries are fixed; everything else in the catalog is.";
            problem.Add("What this means", meaning);
            return problem;
        }

        /// <summary>module “agentflow” (AgentFlow 1.5.0); module entry 2; the modules list.</summary>
        internal static string EntryText(CatalogRejection refused)
        {
            if (refused == null) return "";
            if (refused.Index < 0) return "the " + refused.Kind + "s list";
            string detail = (refused.Name + (refused.Version.Length > 0 ? " " + refused.Version : "")).Trim();
            string named = string.IsNullOrEmpty(refused.Id)
                ? refused.Kind + " entry " + Number(refused.Index + 1)
                : refused.Kind + " “" + refused.Id + "”";
            return detail.Length > 0 ? named + " (" + detail + ")" : named;
        }

        private static string WhenText(DateTime when, string occasion)
        {
            return "Today at " + when.ToString("t", CultureInfo.CurrentCulture) +
                   (string.IsNullOrEmpty(occasion) ? "." : ", " + occasion + ".");
        }
    }

    /// <summary>
    /// What the Modules pane's problem panel shows (the owner's mockup M2): a title naming the case and labelled
    /// rows. Pure data, built by <see cref="CatalogText"/> so its words are tested without a window, and written
    /// out the same way for Copy details and the log.
    /// </summary>
    internal sealed class CatalogProblem
    {
        /// <summary>Amber (entries skipped, the rest works) rather than red (nothing could be read).</summary>
        internal bool Warning;
        internal string Title = "";
        internal readonly List<KeyValuePair<string, string>> Rows = new List<KeyValuePair<string, string>>();

        internal void Add(string label, string value)
        {
            Rows.Add(new KeyValuePair<string, string>(label, value ?? ""));
        }

        /// <summary>The text Copy details puts on the clipboard: the title, then one "Label: value" line per row.</summary>
        internal string ForCopy()
        {
            var text = new StringBuilder(Title);
            foreach (KeyValuePair<string, string> row in Rows)
                text.Append(Environment.NewLine).Append(row.Key).Append(": ").Append(row.Value);
            return text.ToString();
        }

        /// <summary>The same words on one line, for the diagnostic log.</summary>
        internal string ForLog()
        {
            return ForCopy().Replace(Environment.NewLine, " | ");
        }
    }

    /// <summary>
    /// What a module is handed of one catalog read, for one <see cref="CatalogKinds"/> kind (lane
    /// feature/abi-pane-actions, BACKLOG N-catalog-insight-05). ONE conversion behind both IHost.FetchCatalogItemsAsync
    /// and ICatalogListing.FetchCatalogListingAsync (host 1.7.0), so the offered list cannot differ between the two, and
    /// pure, so --catalog-selftest asserts it without a network.
    ///
    /// A refused entry crosses as its id, its position and <see cref="CatalogRejection.Category"/>, and as nothing
    /// else: never <see cref="CatalogRejection.Rule"/>, Name or Version, which hold the catalog's own text. The panes
    /// show those through <see cref="CatalogText.Echo"/>, bounded; a module would be a second renderer of remote text
    /// with none of that, and its words for a category are its own. Considered and refused: handing modules the
    /// sanitised rule, which would make the host's rule wording an ABI no clause could be reworded under.
    /// </summary>
    internal static class CatalogForModules
    {
        internal static CatalogListing ListingFrom(RemoteCatalog catalog, string kind)
        {
            var items = new List<CatalogItem>();
            var refused = new List<RefusedCatalogItem>();
            string refusalKind = null;
            if (catalog != null && IsPackKind(kind))
            {
                refusalKind = CatalogRejection.Pack;
                foreach (CatalogPack pack in catalog.Packs)
                    items.Add(new CatalogItem
                    {
                        Id = pack.Id,
                        Name = pack.Name,
                        Group = pack.Group,
                        Description = pack.Description,
                        Bytes = pack.Bytes,
                        Count = pack.Count,
                    });
            }
            else if (catalog != null && IsPetKind(kind))
            {
                refusalKind = CatalogRejection.Companion;
                foreach (CatalogCompanion pet in catalog.Pets)
                    items.Add(new CatalogItem
                    {
                        Id = pet.Id,
                        Name = pet.Name,
                        Group = pet.Author ?? "",   // pets have no collection; the author is the useful grouping
                        Description = "",
                        Bytes = pet.Bytes,
                        Count = 0,
                    });
            }
            if (refusalKind != null)
                foreach (CatalogRejection rejection in catalog.RefusedOf(refusalKind))
                    refused.Add(new RefusedCatalogItem
                    {
                        // The parser hands Refuse an id only once it passed IdRule, and "" otherwise. Checked again
                        // here rather than trusted, because this is the one string of the catalog's a module gets.
                        Id = !string.IsNullOrEmpty(rejection.Id) && SecureDownload.IsSafeId(rejection.Id) ? rejection.Id : "",
                        Position = rejection.Index < 0 ? 0 : rejection.Index + 1,
                        Reason = rejection.Category,
                    });
            return new CatalogListing { Items = items, Refused = refused };
        }

        internal static bool IsPackKind(string kind)
        {
            return string.Equals(kind, CatalogKinds.Pack, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPetKind(string kind)
        {
            return string.Equals(kind, CatalogKinds.Pet, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Runtime-fetched content catalog. HTTPS-trusted: the catalog itself is fetched over TLS from the
    /// project repo, and every asset it lists is downloaded and SHA-256-verified against the catalog
    /// before install (pets also pass <see cref="CompanionXmlValidator"/>; packs pass the fortune importer).
    /// Content added to the repo appears live with no new build. The bundled/offline content is the
    /// fallback; this only reveals what is not already present locally.
    /// </summary>
    internal static class RemoteCatalogClient
    {
        internal const string Owner = "bigfnj";
        internal const string Repository = "desktop-ai-companion";

        // Branch-pinned so content published to the repo is visible without shipping a new app build.
        internal const string CatalogUrl =
            "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/catalog.json";

        private const int MaximumCatalogBytes = 512 * 1024;
        internal const int MaximumEntries = 512;
        // Ceiling for a catalog's animation/sound counts. The largest shipped companion carries 1133
        // animations, so this is roughly 9x the real maximum: generous enough never to refuse a real pet,
        // tight enough that a malformed entry is refused rather than rendered.
        private const int MaximumCountedItems = 10000;
        internal const int MaximumModuleBytes = 100 * 1024 * 1024;   // generous but bounded module zip size

        public static async Task<RemoteCatalog> FetchAsync(CancellationToken cancellationToken)
        {
            byte[] bytes = await FetchBytesAsync(false, cancellationToken).ConfigureAwait(false);
            return ParseBytes(bytes);
        }

        /// <summary>One download of catalog.json, URL-validated, bounded, uncached.</summary>
        private static async Task<byte[]> FetchBytesAsync(bool proxySignIn, CancellationToken cancellationToken)
        {
            Uri uri;
            string urlError;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(
                    CatalogUrl, Owner, Repository, out uri, out urlError))
                throw new InvalidDataException("Catalog URL is invalid: " + urlError);

            try
            {
                return await SecureDownload.DownloadBytesAsync(
                    uri, MaximumCatalogBytes, proxySignIn, cancellationToken).ConfigureAwait(false);
            }
            // The size cap is the one InvalidDataException the download raises, and it means the catalog was
            // REACHED and is bigger than this app takes: a refusal in the catalog's words, not "couldn't reach".
            catch (InvalidDataException ex)
            {
                throw new CatalogRejectedException(
                    "catalog.json is larger than the " + CatalogText.Number(MaximumCatalogBytes) +
                    " bytes this app downloads", ex);
            }
        }

        // ---- short-lived shared copy ---------------------------------------------------------------------
        // Opening Preferences, then Modules, then Pets used to download catalog.json three times, and now
        // that both panes refresh themselves on open it would be worse. One in-memory copy, reused for a
        // short window, collapses that to one.
        //
        // Deliberately in memory and short-lived rather than a file cache. This only has to span a few
        // seconds of one user clicking through panes; persisting it would add a TTL, a corrupt-file path and
        // a stale-across-sessions failure mode to save a fetch nobody is waiting on.
        //
        // The copy is the RAW BYTES, with the parse hung off them (F286). The launch's three due checks --
        // the app version, the pet freshness, the module scan -- fire within seconds of each other and each
        // downloaded the file for itself, and the app-version check must keep parsing ONLY its block (a pet
        // entry gaining a field must not break it), so it is the bytes the three can share, not the parse.
        private static readonly object SharedLock = new object();
        private static byte[] sharedBytes;
        private static RemoteCatalog sharedCatalog;
        private static DateTimeOffset sharedFetchedUtc = DateTimeOffset.MinValue;

        internal static readonly TimeSpan SharedLifetime = TimeSpan.FromSeconds(90);

        /// <summary>The raw catalog.json, reusing bytes fetched in the last <see cref="SharedLifetime"/>.
        /// Two callers arriving at once may both fetch; that is accepted rather than locked around the
        /// await, because holding a lock across a network call to save one redundant request is the
        /// worse trade.</summary>
        private static Task<byte[]> FetchSharedBytesAsync(bool proxySignIn, CancellationToken cancellationToken)
        {
            return FetchSharedBytesAsync(proxySignIn, cancellationToken, SharedTransportForSelfTest ?? FetchBytesAsync);
        }

        // Loaded-pane tests supply catalog bytes through the same cache, forced refresh and parser as a real fetch.
        internal static Func<bool, CancellationToken, Task<byte[]>> SharedTransportForSelfTest;

        /// <summary>
        /// Bumped by <see cref="InvalidateShared"/> (marathon 2026-12-01, F-A36). A fetch publishes its bytes only into the
        /// generation it began in, so a request that started before a "check now" (or a plain invalidation) and answers
        /// after it cannot put its older bytes back with a fresh stamp: before this, the next pane read them warm for
        /// <see cref="SharedLifetime"/>. Its own caller still gets its answer.
        /// </summary>
        private static long sharedGeneration;

        /// <summary>As above, with the transport passed in: the self-test's seam (F-A36), so the cache's rules are driven
        /// with no request.</summary>
        internal static async Task<byte[]> FetchSharedBytesAsync(bool proxySignIn, CancellationToken cancellationToken,
            Func<bool, CancellationToken, Task<byte[]>> transport)
        {
            long generation;
            lock (SharedLock)
            {
                if (sharedBytes != null &&
                    DateTimeOffset.UtcNow - sharedFetchedUtc < SharedLifetime)
                    return sharedBytes;
                generation = sharedGeneration;
            }
            byte[] fetched = await transport(proxySignIn, cancellationToken).ConfigureAwait(false);
            lock (SharedLock)
            {
                if (generation == sharedGeneration)
                {
                    sharedBytes = fetched;
                    sharedCatalog = null;   // parsed on first demand, from these bytes
                    sharedFetchedUtc = DateTimeOffset.UtcNow;
                }
            }
            return fetched;
        }

        /// <summary>
        /// The catalog, reusing a copy fetched in the last <see cref="SharedLifetime"/> if there is one.
        /// On a warm cache this returns from inside the lock with no await executed, and the panes are
        /// written for exactly that (they fetch from Loaded, never from a constructor).
        /// </summary>
        public static Task<RemoteCatalog> FetchSharedAsync(CancellationToken cancellationToken)
        {
            return FetchSharedAsync(false, cancellationToken);
        }

        /// <summary>A host-dispatched interactive catalog operation can opt into proxy authentication.</summary>
        internal static async Task<RemoteCatalog> FetchSharedAsync(bool proxySignIn, CancellationToken cancellationToken)
        {
            lock (SharedLock)
            {
                if (sharedCatalog != null &&
                    DateTimeOffset.UtcNow - sharedFetchedUtc < SharedLifetime)
                    return sharedCatalog;
            }
            byte[] bytes = await FetchSharedBytesAsync(proxySignIn, cancellationToken).ConfigureAwait(false);
            // A parse that THROWS is never kept: sharedCatalog stays null, so each caller in the window re-reads
            // the same bytes and gets the same refusal, and the next fetch after the window (or any "check now")
            // reads the catalog afresh. Nothing here stamps a check as done; the callers stamp, on success only.
            RemoteCatalog parsed = ParseBytes(bytes);
            lock (SharedLock)
            {
                // Only if these are still the bytes on hand: a refresh that landed meanwhile owns the slot.
                if (ReferenceEquals(sharedBytes, bytes)) sharedCatalog = parsed;
            }
            // Once per read, not once per pane: every entry refused, with its rule, so the log says what the
            // panes summarise (feature/catalog-insight).
            if (parsed.Rejected.Count > 0)
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, "[catalog] " + CatalogText.RefusedForLog(parsed));
            if (parsed.VariantsRefused.Count > 0)
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, "[catalog] " + CatalogText.VariantsRefusedForLog(parsed));
            return parsed;
        }

        /// <summary>
        /// A user-initiated "check now": drop the shared copy AND refill it with what the check finds, so the
        /// other pane and the launch checks reuse the answer instead of fetching again (F286). Invalidating
        /// alone made the button honest and the next pane redundant.
        /// </summary>
        /// <param name="proxySignIn">True only from the host's own Check buttons, which are the press that may send the
        /// user's Windows sign-in to an authenticating proxy (N-audit-1106-387, revised).</param>
        public static async Task<RemoteCatalog> RefreshSharedAsync(bool proxySignIn, CancellationToken cancellationToken)
        {
            InvalidateShared();
            return await FetchSharedAsync(proxySignIn, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Drop the shared copy, so the next caller fetches. For a user-initiated "check now",
        /// where reusing a cached answer would make the button look broken.</summary>
        internal static void InvalidateShared()
        {
            lock (SharedLock) { sharedBytes = null; sharedCatalog = null; sharedFetchedUtc = DateTimeOffset.MinValue; sharedGeneration++; }
        }

        /// <summary>
        /// Read just the published APP version out of the catalog ("app": { "version": "1.9.8" }).
        ///
        /// Separate from <see cref="FetchAsync"/> on purpose: the launch update check wants one string and
        /// must not depend on the whole catalog parsing cleanly, so a pet entry gaining a field it does not
        /// understand cannot break it. Returns "" when the block is absent, which is what an older catalog
        /// looks like and reads as "nothing to report".
        /// </summary>
        public static async Task<string> FetchAppVersionAsync(CancellationToken cancellationToken)
        {
            Uri uri;
            string urlError;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(
                    CatalogUrl, Owner, Repository, out uri, out urlError))
                return "";

            // The SHARED bytes (F286), parsed here for the one block this check understands: the other two
            // launch checks read the same download, and neither this nor they fetch twice within the window.
            //
            // REFUSING, not "": an unreadable catalog is a failed check, and AppUpdateCheck.MaybeCheckAsync stamps
            // whatever this returns as a completed weekly answer. Returning "" for a catalog published broken told
            // every launch in that window "nothing newer" for a week. An ABSENT app block is still "" and still
            // stamps: that is what an older catalog looks like, and it is an answer (feature/catalog-insight).
            byte[] bytes = await FetchSharedBytesAsync(false, cancellationToken).ConfigureAwait(false);
            return ParseAppVersion(SecureDownload.DecodeUtf8(bytes), true);
        }

        /// <summary>The "app.version" string, or "" when absent/malformed. Pure, so the parse is testable
        /// without a network.</summary>
        internal static string ParseAppVersion(string json)
        {
            return ParseAppVersion(json, false);
        }

        /// <summary>
        /// As <see cref="ParseAppVersion(string)"/>; with <paramref name="refuseUnreadable"/> a catalog that
        /// cannot be read -- not JSON, not an object, an app block or version of the wrong shape -- is a
        /// <see cref="CatalogRejectedException"/> naming why, instead of "". An absent app block or version is
        /// "" either way. The launch check and --catalog-parse-file pass true; the lenient form is what the
        /// footer's tests have always pinned.
        /// </summary>
        internal static string ParseAppVersion(string json, bool refuseUnreadable)
        {
            string reason = null;
            string found = "";
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(json ?? ""))
                {
                    JsonElement app;
                    JsonElement version;
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        reason = "catalog.json is not a JSON object";
                    else if (!doc.RootElement.TryGetProperty("app", out app)) { }
                    else if (app.ValueKind != JsonValueKind.Object)
                        reason = "the app block is not a JSON object";
                    else if (!app.TryGetProperty("version", out version)) { }
                    else if (version.ValueKind != JsonValueKind.String)
                        reason = "app.version is not a string";
                    else
                    {
                        string text = version.GetString() ?? "";
                        if (text.Length > 32) reason = CatalogText.TooLong("app.version", text.Length, 32);
                        else found = text.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                reason = (ex is JsonException ? "catalog.json is not valid JSON (" : "catalog.json could not be read (") +
                         CatalogText.Echo(ex.Message, 160) + ")";
            }
            if (reason == null) return found;
            if (refuseUnreadable) throw new CatalogRejectedException(reason);
            return "";
        }

        /// <summary>
        /// The reason a catalog asset that fails its SHA-256 check is refused with (feature/host-catalog,
        /// N-catalog-insight-01). The likeliest cause is not tampering but timing: raw.githubusercontent.com
        /// answers with Cache-Control max-age=300 and caches each path apart (measured 2026-10-06), so for up to
        /// five minutes after a publish a fresh catalog can meet a cached old asset, or the reverse, and a retry
        /// a few minutes later succeeds. The refusal itself is unchanged: the bytes are never returned, so
        /// nothing unverified is installed. Refused: commit-pinned asset URLs, which would close the window only
        /// while the stamped commit survives the merge, and a squash or rebase would break every asset at once.
        /// Kept under 200 characters, the length PaneText.Short shows whole.
        /// </summary>
        internal const string HashMismatchReason =
            "Downloaded content failed SHA-256 verification, so nothing was installed. For up to five minutes after " +
            "the catalog is published, GitHub can serve old and new files out of step; try again shortly.";

        /// <summary>Download one catalog asset and verify it against the catalog's SHA-256.</summary>
        public static Task<byte[]> DownloadVerifiedAsync(
            string url,
            string sha256,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            return DownloadVerifiedAsync(url, sha256, maximumBytes, null, false, cancellationToken);
        }

        /// <summary>The host's install and update buttons and an explicitly bound module catalog download can set
        /// <paramref name="proxySignIn"/> for this verified asset.</summary>
        public static Task<byte[]> DownloadVerifiedAsync(
            string url,
            string sha256,
            int maximumBytes,
            bool proxySignIn,
            CancellationToken cancellationToken)
        {
            return DownloadVerifiedAsync(url, sha256, maximumBytes, null, proxySignIn, cancellationToken);
        }

        internal static Task<byte[]> DownloadVerifiedAsync(
            string url,
            string sha256,
            int maximumBytes,
            System.Net.Http.HttpMessageHandler transport,
            CancellationToken cancellationToken)
        {
            return DownloadVerifiedAsync(url, sha256, maximumBytes, transport, false, cancellationToken);
        }

        /// <summary>As above; <paramref name="transport"/> is null in production and a fake in
        /// --security-selftest, which then drives this whole path with no network.</summary>
        internal static async Task<byte[]> DownloadVerifiedAsync(
            string url,
            string sha256,
            int maximumBytes,
            System.Net.Http.HttpMessageHandler transport,
            bool proxySignIn,
            CancellationToken cancellationToken)
        {
            Uri uri;
            string urlError;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(
                    url, Owner, Repository, out uri, out urlError))
                throw new InvalidDataException("Asset URL is invalid: " + urlError);

            // An asset, not the catalog: the stall timeout and the size-scaled cap (N-catalog-insight-03).
            byte[] bytes = await SecureDownload.DownloadBytesAsync(
                uri, maximumBytes, SecureDownload.AssetLimits, transport, proxySignIn, cancellationToken).ConfigureAwait(false);
            try
            {
                SecureDownload.RequireSha256(bytes, sha256);
            }
            catch (InvalidDataException mismatch)
            {
                throw new InvalidDataException(HashMismatchReason, mismatch);
            }
            return bytes;
        }

        /// <summary>
        /// Read a downloaded catalog.json the way the app does: within the download cap, strict UTF-8, then
        /// <see cref="Parse"/>. The one door for every reader of fetched bytes AND for --catalog-parse-file,
        /// which is how the gate, CI and the publish scripts run this app's own parser over the repository's
        /// catalog.json before it can reach master (feature/catalog-insight). A file the app could not have
        /// downloaded or decoded is refused here in the same words a fetch would use.
        /// </summary>
        internal static RemoteCatalog ParseBytes(byte[] bytes)
        {
            if (bytes != null && bytes.Length > MaximumCatalogBytes)
                throw new CatalogRejectedException(
                    "catalog.json is " + CatalogText.Number(bytes.Length) + " bytes, more than the " +
                    CatalogText.Number(MaximumCatalogBytes) + " bytes this app downloads");
            string json;
            try { json = SecureDownload.DecodeUtf8(bytes); }
            catch (DecoderFallbackException ex)
            {
                throw new CatalogRejectedException(
                    "catalog.json is not valid UTF-8 (" + CatalogText.Echo(ex.Message, 120) + ")", ex);
            }
            return Parse(json);
        }

        /// <summary>
        /// Parse catalog.json. Two kinds of failure, kept apart on purpose (feature/catalog-insight).
        ///
        /// STRUCTURAL: not JSON, not an object, a schema version this build does not read, a root licence past
        /// its bound, a list longer than <see cref="MaximumEntries"/>. That refuses the whole catalog with a
        /// <see cref="CatalogRejectedException"/> naming the rule, because nothing in such a file can be trusted
        /// to mean what this build thinks it means.
        ///
        /// ONE ENTRY breaking a rule refuses that entry alone. It goes into <see cref="RemoteCatalog.Rejected"/>
        /// with its id (or its position, when the id is the problem) and the rule, and into none of the lists,
        /// so it is never offered. This used to throw for the WHOLE catalog, and every catalog feature shares
        /// this one parse: on 2026-10-06 one module description 25 characters over its bound took module
        /// updates, pack downloads and the companion gallery away from every installed app, behind a message
        /// that named neither the entry nor the rule (BUG-014). The throw was never an integrity property. The
        /// catalog is HTTPS-trusted from the project repository and every asset it lists is SHA-256-verified on
        /// download; whoever can write catalog.json can write a VALID entry, so refusing the valid neighbours of
        /// an invalid one defends against nothing. TryParsePermissions below records the same lesson one level
        /// down, and the register's entry under feature/catalog-insight records this one.
        ///
        /// The ACCEPT SET is unchanged: each entry's rules are the clauses of the single condition this used
        /// to carry, in that order, so an entry accepted before is accepted now and one refused before is
        /// refused now. Only the consequence moved, from the catalog to the entry.
        /// </summary>
        internal static RemoteCatalog Parse(string json)
        {
            var catalog = new RemoteCatalog();
            JsonNode root;
            try { root = JsonNode.Parse(json ?? ""); }
            catch (JsonException ex)
            {
                throw new CatalogRejectedException(
                    "catalog.json is not valid JSON (" + CatalogText.Echo(ex.Message, 160) + ")", ex);
            }
            if (!(root is JsonObject))
                throw new CatalogRejectedException("catalog.json is not a JSON object");

            JsonArray pets;
            JsonArray packs;
            JsonArray modules;
            string defaultPackLicense;
            try
            {
                int? schema = JsonRead.IntOrNull(root["version"]);
                if (schema != 1)
                    throw new CatalogRejectedException(schema.HasValue
                        ? "catalog.json is schema version " + CatalogText.Number(schema.Value) + ", and this app reads version 1"
                        : "catalog.json declares no schema version, and this app reads version 1");

                // One licence for the whole pack library, declared once at the root. It used to be stamped
                // onto all 158 pack entries: 158 copies of a single fact, because every pack carries the
                // same terms. A pack may still declare its own, so a differently-licensed pack needs no
                // schema change.
                defaultPackLicense = JsonRead.Str(root["packLicense"]).Trim();
                if (defaultPackLicense.Length > 256)
                    throw new CatalogRejectedException(CatalogText.TooLong("packLicense", defaultPackLicense.Length, 256));

                pets = Section(root, "companions", CatalogRejection.Companion, catalog);
                packs = Section(root, "packs", CatalogRejection.Pack, catalog);
                modules = Section(root, "modules", CatalogRejection.Module, catalog);
                RequireListBound(pets, "companions");
                RequireListBound(packs, "packs");
                RequireListBound(modules, "modules");
            }
            catch (CatalogRejectedException) { throw; }
            catch (Exception ex)
            {
                // A root that parsed as an object and still cannot be read (a duplicated key, say).
                throw new CatalogRejectedException(
                    "catalog.json could not be read (" + CatalogText.Echo(ex.Message, 160) + ")", ex);
            }

            var petIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (pets != null)
                for (int index = 0; index < pets.Count; index++)
                {
                    CatalogCompanion pet = null;
                    string named = "";
                    string rule;
                    // Unreadable until a rule function says otherwise: a token that is not an object, or a read
                    // that throws, never reaches one.
                    CatalogRefusalReason category = CatalogRefusalReason.Unreadable;
                    try
                    {
                        JsonObject token = pets[index] as JsonObject;
                        if (token == null) rule = "is not a JSON object";
                        else
                        {
                            pet = new CatalogCompanion
                            {
                                Id = JsonRead.Str(token["id"]).Trim(),
                                Name = JsonRead.Str(token["name"]).Trim(),
                                Author = JsonRead.Str(token["author"]).Trim(),
                                Url = JsonRead.Str(token["url"]).Trim(),
                                Sha256 = JsonRead.Str(token["sha256"]).Trim().ToLowerInvariant(),
                                Bytes = JsonRead.IntOrNull(token["bytes"]) ?? 0,
                                // Absent in a catalog written before these fields existed, which is a supported
                                // state: the card then shows the download size alone, exactly as it used to.
                                Animations = JsonRead.IntOrNull(token["animations"]) ?? 0,
                                Sounds = JsonRead.IntOrNull(token["sounds"]) ?? 0
                            };
                            rule = IdRule(pet.Id, petIds, out category);
                            if (rule == null) { named = pet.Id; rule = PetRule(pet, out category); }
                        }
                    }
                    catch (Exception ex) { rule = "could not be read (" + CatalogText.Echo(ex.Message, 120) + ")"; category = CatalogRefusalReason.Unreadable; }
                    if (rule != null)
                    {
                        Refuse(catalog, CatalogRejection.Companion, index, named, rule, pet != null ? pet.Name : "", "", category);
                        continue;
                    }
                    // The tick variant is read only on an entry that is offered, and a variant this build refuses costs
                    // the variant alone: the entry stays, with the classic file every older app installs.
                    string variantRule;
                    try { pet.Tick = ReadTickVariant(pets[index] as JsonObject, pet.Id, out variantRule); }
                    catch (Exception ex) { pet.Tick = null; variantRule = "could not be read (" + CatalogText.Echo(ex.Message, 120) + ")"; }
                    if (variantRule != null)
                        catalog.VariantsRefused.Add(new CatalogRejection
                        {
                            Kind = CatalogRejection.Companion, Index = index, Id = pet.Id,
                            Rule = "tick variant " + variantRule + ", so the classic file is offered",
                            Name = CatalogText.Echo(pet.Name, 64), Category = CatalogRefusalReason.Other,
                        });
                    catalog.Pets.Add(pet);
                }

            var packIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (packs != null)
                for (int index = 0; index < packs.Count; index++)
                {
                    CatalogPack pack = null;
                    string named = "";
                    string rule;
                    CatalogRefusalReason category = CatalogRefusalReason.Unreadable;   // as for companions above
                    try
                    {
                        JsonObject token = packs[index] as JsonObject;
                        if (token == null) rule = "is not a JSON object";
                        else
                        {
                            pack = new CatalogPack
                            {
                                Id = JsonRead.Str(token["id"]).Trim(),
                                Name = JsonRead.Str(token["name"]).Trim(),
                                Group = JsonRead.Str(token["group"]).Trim(),
                                Description = JsonRead.Str(token["desc"]).Trim(),
                                License = token["license"] != null
                                    ? JsonRead.Str(token["license"]).Trim()
                                    : defaultPackLicense,
                                Url = JsonRead.Str(token["url"]).Trim(),
                                Sha256 = JsonRead.Str(token["sha256"]).Trim().ToLowerInvariant(),
                                Bytes = JsonRead.IntOrNull(token["bytes"]) ?? 0,
                                Count = JsonRead.IntOrNull(token["count"]) ?? 0,
                                DataSchema = JsonRead.IntOrNull(token["dataSchema"]) ?? 0
                            };
                            rule = IdRule(pack.Id, packIds, out category);
                            if (rule == null) { named = pack.Id; rule = PackRule(pack, out category); }
                        }
                    }
                    catch (Exception ex) { rule = "could not be read (" + CatalogText.Echo(ex.Message, 120) + ")"; category = CatalogRefusalReason.Unreadable; }
                    if (rule != null)
                    {
                        Refuse(catalog, CatalogRejection.Pack, index, named, rule, pack != null ? pack.Name : "", "", category);
                        continue;
                    }
                    catalog.Packs.Add(pack);
                }

            // (see TryParsePermissions below for why an unknown flag name is dropped rather than fatal)
            var moduleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (modules != null)
                for (int index = 0; index < modules.Count; index++)
                {
                    CatalogModule module = null;
                    string named = "";
                    string rule;
                    // A module entry's own rules stay Other (ModuleRule names none): no module browses this kind.
                    CatalogRefusalReason category = CatalogRefusalReason.Unreadable;
                    try
                    {
                        JsonObject token = modules[index] as JsonObject;
                        if (token == null) rule = "is not a JSON object";
                        else
                        {
                            string permissionText = JsonRead.Str(token["permissions"]).Trim();
                            ModulePermissions permissions;
                            int unknownPermissions;
                            bool permissionsValid = TryParsePermissions(permissionText, out permissions, out unknownPermissions);
                            module = new CatalogModule
                            {
                                Id = JsonRead.Str(token["id"]).Trim(),
                                Name = JsonRead.Str(token["name"]).Trim(),
                                Description = JsonRead.Str(token["desc"]).Trim(),
                                Version = JsonRead.Str(token["version"]).Trim(),
                                Url = JsonRead.Str(token["url"]).Trim(),
                                Sha256 = JsonRead.Str(token["sha256"]).Trim().ToLowerInvariant(),
                                Bytes = JsonRead.IntOrNull(token["bytes"]) ?? 0,
                                Permissions = permissions,
                                UnknownPermissions = unknownPermissions,
                                MinHostVersion = JsonRead.Str(token["minHostVersion"]).Trim()
                            };
                            rule = IdRule(module.Id, moduleIds, out category);
                            if (rule == null) { named = module.Id; rule = ModuleRule(module, permissionsValid, permissionText); }
                        }
                    }
                    catch (Exception ex) { rule = "could not be read (" + CatalogText.Echo(ex.Message, 120) + ")"; category = CatalogRefusalReason.Unreadable; }
                    if (rule != null)
                    {
                        Refuse(catalog, CatalogRejection.Module, index, named, rule,
                            module != null ? module.Name : "", module != null ? module.Version : "", category);
                        continue;
                    }
                    catalog.Modules.Add(module);
                }

            return catalog;
        }

        /// <summary>
        /// The list under <paramref name="key"/>: null when it is absent (an older or smaller catalog), and null
        /// with a refusal of the whole list recorded when it is there but is not a list. That second case used to
        /// read as an empty list in silence, so a catalog whose "modules" had become an object offered no module
        /// and said nothing; now it says so, and the other two lists are unaffected.
        /// </summary>
        private static JsonArray Section(JsonNode root, string key, string kind, RemoteCatalog catalog)
        {
            JsonNode node = root[key];
            if (node == null) return null;
            JsonArray list = node as JsonArray;
            if (list == null)
                catalog.Rejected.Add(new CatalogRejection
                {
                    Kind = kind,
                    Index = -1,
                    Id = "",
                    Rule = "the list is not a JSON array, so no " + kind + " is offered",
                    Category = CatalogRefusalReason.ListUnreadable,
                });
            return list;
        }

        /// <summary>A list longer than <see cref="MaximumEntries"/> is a bound on the whole document, not an
        /// entry's fault, so it still refuses the catalog.</summary>
        private static void RequireListBound(JsonArray list, string key)
        {
            if (list != null && list.Count > MaximumEntries)
                throw new CatalogRejectedException(
                    "the catalog lists " + CatalogText.Number(list.Count) + " " + key + ", and the limit is " +
                    CatalogText.Number(MaximumEntries));
        }

        private static void Refuse(RemoteCatalog catalog, string kind, int index, string id, string rule,
            string name, string version, CatalogRefusalReason category)
        {
            catalog.Rejected.Add(new CatalogRejection
            {
                Kind = kind, Index = index, Id = id ?? "", Rule = rule,
                Name = CatalogText.Echo(name, 64), Version = CatalogText.Echo(version, 32),
                Category = category,
            });
        }

        /// <summary>
        /// The id half every entry kind shares, in the old condition's order: safe, then unique. The rule broken,
        /// or null. An id that fails either names the entry by its position (the id is the problem), with the id
        /// itself echoed through <see cref="CatalogText.Echo"/>. A refused entry's id still counts as seen, as it
        /// did when the uniqueness check ran ahead of the rest, so a second entry with that id reads as the
        /// duplicate it is rather than quietly standing in for the first.
        ///
        /// <paramref name="category"/> is set AHEAD of each clause rather than on its return, so each clause's own
        /// line is unchanged; it ends as Other when no clause refused.
        /// </summary>
        private static string IdRule(string id, HashSet<string> seen, out CatalogRefusalReason category)
        {
            category = CatalogRefusalReason.BadId;
            if (string.IsNullOrEmpty(id)) return "has no id";
            if (!SecureDownload.IsSafeId(id))
                return "id \"" + CatalogText.Echo(id, 40) + "\" is not a valid id (1 to 64 letters, digits, '.', '_' " +
                       "or '-', not starting or ending with a symbol, and not a Windows device name such as CON)";
            category = CatalogRefusalReason.DuplicateId;
            if (!seen.Add(id)) return "id \"" + id + "\" is already used by an earlier entry";
            category = CatalogRefusalReason.Other;
            return null;
        }

        /// <summary>A companion entry's own rules, in the old condition's order: the rule broken, or null. Each clause
        /// sets <paramref name="category"/> beside its own words, the one place both are chosen (host 1.7.0).</summary>
        private static string PetRule(CatalogCompanion pet, out CatalogRefusalReason category)
        {
            category = CatalogRefusalReason.BadText;
            if (string.IsNullOrWhiteSpace(pet.Name)) return "has no name";
            if (pet.Name.Length > 128) return CatalogText.TooLong("name", pet.Name.Length, 128);
            if (pet.Author.Length > 128) return CatalogText.TooLong("author", pet.Author.Length, 128);
            category = CatalogRefusalReason.OutOfBounds;
            if (pet.Bytes < 1 || pet.Bytes > CompanionXmlValidator.MaximumXmlBytes)
                return CatalogText.OutOfRange("bytes", pet.Bytes, 1, CompanionXmlValidator.MaximumXmlBytes);
            // Bounded like every other number here. These only ever render as text, so the risk is a nonsense
            // card rather than anything unsafe -- but an entry this file cannot believe is an entry it rejects,
            // and the largest shipped pet carries 1133.
            if (pet.Animations < 0 || pet.Animations > MaximumCountedItems)
                return CatalogText.OutOfRange("animations", pet.Animations, 0, MaximumCountedItems);
            if (pet.Sounds < 0 || pet.Sounds > MaximumCountedItems)
                return CatalogText.OutOfRange("sounds", pet.Sounds, 0, MaximumCountedItems);
            category = CatalogRefusalReason.BadChecksum;
            if (!IsSha256(pet.Sha256)) return "sha256 is not 64 hex characters";
            category = CatalogRefusalReason.UntrustedAddress;
            if (!IsPetAssetUrl(pet.Url, pet.Id))
                return "url is not this repository's Companions/" + pet.Id + "/animations.xml on raw.githubusercontent.com";
            category = CatalogRefusalReason.Other;
            return null;
        }

        /// <summary>The most members one tick variant may list: about twenty times the largest pack in the shipped set.</summary>
        internal const int MaximumTickMembers = 64;

        /// <summary>
        /// The entry's tick variant (N-shipped-shimeji-tick-01): null with a null rule when it has none, null with the
        /// rule broken when this build refuses it, or the variant. Every clause is the variant's own; the entry's rules
        /// have already passed. The floor is read STRICTLY, unlike a module's MinHostVersion, which is permissive by
        /// design (ModuleHostRequirement): a module whose floor cannot be read still loads, but a variant whose floor
        /// cannot be read must not reach a host that may be too old for it, so the variant is refused and the classic
        /// file, which every host reads, is what is offered.
        /// </summary>
        private static CatalogTickVariant ReadTickVariant(JsonObject entry, string id, out string rule)
        {
            rule = null;
            JsonNode node = entry != null ? entry["tick"] : null;
            if (node == null) return null;
            JsonObject tick = node as JsonObject;
            if (tick == null) { rule = "is not a JSON object"; return null; }
            var variant = new CatalogTickVariant
            {
                MinHostVersion = JsonRead.Str(tick["minHostVersion"]).Trim(),
                PackId = JsonRead.Str(tick["pack"]),
                MainKey = JsonRead.Str(tick["main"]),
                Animations = JsonRead.IntOrNull(tick["animations"]) ?? 0,
                Sounds = JsonRead.IntOrNull(tick["sounds"]) ?? 0,
            };
            rule = TickVariantRule(variant, tick["members"], id);
            return rule == null ? variant : null;
        }

        /// <summary>A tick variant's rules: the rule broken, or null. Fills <paramref name="variant"/>'s members as it reads
        /// them.</summary>
        private static string TickVariantRule(CatalogTickVariant variant, JsonNode membersNode, string id)
        {
            if (variant.MinHostVersion.Length == 0) return "has no minHostVersion";
            if (variant.MinHostVersion.Length > 32) return CatalogText.TooLong("minHostVersion", variant.MinHostVersion.Length, 32);
            if (!CatalogTickInstall.TryParseFloor(variant.MinHostVersion))
                return "minHostVersion \"" + CatalogText.Echo(variant.MinHostVersion, 32) + "\" is not 1 to 4 dot-separated numbers";
            // Bounded here, not judged: the format's pack id rule is the validator's, and the install holds every downloaded
            // member's validated header to this exact id, so an id the format refuses can never be installed. Restating the
            // rule here would be a second copy of it, in a file Companion Studio does not link.
            if (variant.PackId.Length < 1 || variant.PackId.Length > 64 || HasControl(variant.PackId))
                return "pack \"" + CatalogText.Echo(variant.PackId, 64) + "\" is not 1 to 64 characters without a control character";
            if (variant.Animations < 0 || variant.Animations > MaximumCountedItems)
                return CatalogText.OutOfRange("animations", variant.Animations, 0, MaximumCountedItems);
            if (variant.Sounds < 0 || variant.Sounds > MaximumCountedItems)
                return CatalogText.OutOfRange("sounds", variant.Sounds, 0, MaximumCountedItems);
            JsonArray members = membersNode as JsonArray;
            if (members == null) return "has no members list";
            if (members.Count < 1 || members.Count > MaximumTickMembers)
                return CatalogText.OutOfRange("members", members.Count, 1, MaximumTickMembers);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int position = 0; position < members.Count; position++)
            {
                JsonObject token = members[position] as JsonObject;
                string where = "member " + (position + 1).ToString(CultureInfo.InvariantCulture);
                if (token == null) return where + " is not a JSON object";
                var member = new CatalogTickMember
                {
                    Key = JsonRead.Str(token["key"]),
                    Url = JsonRead.Str(token["url"]).Trim(),
                    Sha256 = JsonRead.Str(token["sha256"]).Trim().ToLowerInvariant(),
                    Bytes = JsonRead.IntOrNull(token["bytes"]) ?? 0,
                };
                if (!ShimejiFormatValidator.IsMemberKey(member.Key))
                    return where + " key \"" + CatalogText.Echo(member.Key, 64) + "\" is not a member key";
                where += " \"" + CatalogText.Echo(member.Key, 64) + "\"";
                if (!keys.Add(member.Key)) return where + " is listed twice";
                if (member.Bytes < 1 || member.Bytes > CompanionXmlValidator.MaximumXmlBytes)
                    return where + " " + CatalogText.OutOfRange("bytes", member.Bytes, 1, CompanionXmlValidator.MaximumXmlBytes);
                if (!IsSha256(member.Sha256)) return where + " sha256 is not 64 hex characters";
                string file;
                if (!IsTickMemberUrl(member.Url, id, out file))
                    return where + " url is not this repository's Companions/" + id + "/tick/<file>.xml on raw.githubusercontent.com";
                if (!files.Add(file)) return where + " url names a file another member uses";
                variant.Members.Add(member);
            }
            if (!keys.Contains(variant.MainKey))
                return "main \"" + CatalogText.Echo(variant.MainKey, 64) + "\" is not one of its members";
            return null;
        }

        private static bool HasControl(string text)
        {
            foreach (char c in text) if (char.IsControl(c)) return true;
            return false;
        }

        /// <summary>A tick member's address: owner / repo / &lt;ref&gt; / Companions / &lt;id&gt; / tick / &lt;file&gt;.xml, the file a
        /// safe id, so it is a name the generator chose rather than a member key (which may hold spaces).</summary>
        private static bool IsTickMemberUrl(string url, string id, out string file)
        {
            file = null;
            Uri uri;
            string error;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(url, Owner, Repository, out uri, out error)) return false;
            string[] p = uri.AbsolutePath.Trim('/').Split('/');
            if (p.Length < 7 ||
                !string.Equals(p[p.Length - 4], "Companions", StringComparison.Ordinal) ||
                !string.Equals(p[p.Length - 3], id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(p[p.Length - 2], "tick", StringComparison.Ordinal) ||
                !p[p.Length - 1].EndsWith(".xml", StringComparison.Ordinal))
                return false;
            string stem = p[p.Length - 1].Substring(0, p[p.Length - 1].Length - ".xml".Length);
            if (!SecureDownload.IsSafeId(stem)) return false;
            file = p[p.Length - 1];
            return true;
        }

        /// <summary>A pack entry's own rules, in the old condition's order: the rule broken, or null, with its category
        /// set beside it as in <see cref="PetRule"/>.</summary>
        private static string PackRule(CatalogPack pack, out CatalogRefusalReason category)
        {
            category = CatalogRefusalReason.BadText;
            if (string.IsNullOrWhiteSpace(pack.Name)) return "has no name";
            if (pack.Name.Length > 128) return CatalogText.TooLong("name", pack.Name.Length, 128);
            if (pack.Group.Length > 128) return CatalogText.TooLong("group", pack.Group.Length, 128);
            if (pack.Description.Length > 1024) return CatalogText.TooLong("description", pack.Description.Length, 1024);
            if (pack.License.Length > 256) return CatalogText.TooLong("license", pack.License.Length, 256);
            category = CatalogRefusalReason.UnsupportedFormat;
            if (pack.DataSchema != 1 && pack.DataSchema != 2)
                return (pack.DataSchema == 0 ? "dataSchema is missing or 0" : "dataSchema is " + CatalogText.Number(pack.DataSchema)) +
                       ", and this app reads 1 or 2";
            category = CatalogRefusalReason.BadChecksum;
            if (!IsSha256(pack.Sha256)) return "sha256 is not 64 hex characters";
            category = CatalogRefusalReason.UntrustedAddress;
            if (!IsPackAssetUrl(pack.Url, pack.Id))
                return "url is not this repository's packs/" + pack.Id + ".txt on raw.githubusercontent.com";
            // Reuse the same runtime-loadability bounds the embedded catalog enforces. The policy decides; the
            // words name whichever of its two bounds the entry is outside.
            category = CatalogRefusalReason.OutOfBounds;
            string packError;
            if (!FortunePackLoadPolicy.TryValidatePackMetadata(pack.Bytes, pack.Count, out packError))
                return pack.Bytes < 1 || pack.Bytes > FortunePackLoadPolicy.MaximumFileBytes
                    ? CatalogText.OutOfRange("bytes", pack.Bytes, 1, FortunePackLoadPolicy.MaximumFileBytes)
                    : CatalogText.OutOfRange("count", pack.Count, 1, FortunePackLoadPolicy.MaximumEntries);
            category = CatalogRefusalReason.Other;
            return null;
        }

        private static string ModuleRule(CatalogModule module, bool permissionsValid, string permissionText)
        {
            if (string.IsNullOrWhiteSpace(module.Name)) return "has no name";
            if (module.Name.Length > 128) return CatalogText.TooLong("name", module.Name.Length, 128);
            if (module.Description.Length > 1024)
                return CatalogText.TooLong("description", module.Description.Length, 1024);
            if (string.IsNullOrWhiteSpace(module.Version)) return "has no version";
            if (module.Version.Length > 32) return CatalogText.TooLong("version", module.Version.Length, 32);
            // Bounded like Version beside it. Absent is fine (every host satisfies ""), nonsense is not.
            if (module.MinHostVersion.Length > 32)
                return CatalogText.TooLong("minHostVersion", module.MinHostVersion.Length, 32);
            if (!permissionsValid)
                return string.IsNullOrEmpty(permissionText)
                    ? "permissions is empty (a module that needs none lists None)"
                    : "permissions \"" + CatalogText.Echo(permissionText, 80) + "\" has an empty item";
            if (module.Bytes < 1 || module.Bytes > MaximumModuleBytes)
                return CatalogText.OutOfRange("bytes", module.Bytes, 1, MaximumModuleBytes);
            if (!IsSha256(module.Sha256)) return "sha256 is not 64 hex characters";
            if (!IsModuleAssetUrl(module.Url, module.Id))
                return "url is not this repository's modules-dist/" + module.Id + ".zip on raw.githubusercontent.com";
            return null;
        }

        /// <summary>
        /// Parse a comma-separated permission list, DROPPING names this build does not know instead of
        /// rejecting the entry.
        ///
        /// This used to be a single Enum.TryParse over the whole string, and a miss failed the entire
        /// catalog -- not the entry -- because every catalog feature shares one fetch. So the first release
        /// to add a permission name silently took the Modules pane, the weekly update check, fortune-pack
        /// browsing AND the Pets gallery away from every older host. It had already happened once, unnoticed:
        /// Pets shipped in 1.4.4, so a v1.4.2 host cannot parse today's catalog at all.
        ///
        /// An unrecognised flag means "a capability this build does not know about", which is a normal
        /// consequence of a newer host existing -- not corruption. An empty or malformed list is still rejected.
        ///
        /// COUNTED, NOT ONLY DROPPED (N-audit-1201-F-C09). This said the module's own MinHostVersion is what refuses such a
        /// module, but the floor policy (docs/VERSIONING.md section 3, docs/module-authoring.md) tells authors NOT to raise
        /// the floor for a new flag, so a host one release behind loads it, and dropped the name from the row's "wants:" line
        /// and from the widening question without a word. <paramref name="unknown"/> counts the names dropped, and the pane
        /// says the module asks for that many permissions this app cannot name.
        /// </summary>
        internal static bool TryParsePermissions(string text, out ModulePermissions permissions, out int unknown)
        {
            permissions = ModulePermissions.None;
            unknown = 0;
            if (text == null) return false;
            string trimmed = text.Trim();
            if (trimmed.Length == 0) return false;

            var unknownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in trimmed.Split(','))
            {
                string name = part.Trim();
                if (name.Length == 0) return false;   // "Speech,,Storage" is malformed, not forward-compatible
                ModulePermissions one;
                if (Enum.TryParse(name, true, out one) && Enum.IsDefined(typeof(ModulePermissions), one))
                    permissions |= one;
                else
                    unknownNames.Add(name);   // a flag from a newer host: kept out of the flags, and counted once per name
            }
            unknown = unknownNames.Count;
            return true;
        }

        private static bool IsSha256(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 64) return false;
            foreach (char c in value)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        private static bool IsPetAssetUrl(string url, string id)
        {
            Uri uri;
            string error;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(
                    url, Owner, Repository, out uri, out error))
                return false;
            string[] p = uri.AbsolutePath.Trim('/').Split('/');
            // owner / repo / <ref> / Companions / <id> / animations.xml  (the folder was Pets before the 1.0.0 rename)
            return p.Length >= 6 &&
                string.Equals(p[p.Length - 3], "Companions", StringComparison.Ordinal) &&
                string.Equals(p[p.Length - 2], id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p[p.Length - 1], "animations.xml", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPackAssetUrl(string url, string id)
        {
            Uri uri;
            string error;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(
                    url, Owner, Repository, out uri, out error))
                return false;
            string[] p = uri.AbsolutePath.Trim('/').Split('/');
            // owner / repo / <ref> / packs / <id>.txt
            return p.Length >= 5 &&
                string.Equals(p[p.Length - 2], "packs", StringComparison.Ordinal) &&
                string.Equals(p[p.Length - 1], id + ".txt", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsModuleAssetUrl(string url, string id)
        {
            Uri uri;
            string error;
            if (!SecureDownload.TryValidateBranchRawGitHubUrl(
                    url, Owner, Repository, out uri, out error))
                return false;
            string[] p = uri.AbsolutePath.Trim('/').Split('/');
            // owner / repo / <ref> / modules-dist / <id>.zip
            return p.Length >= 5 &&
                string.Equals(p[p.Length - 2], "modules-dist", StringComparison.Ordinal) &&
                string.Equals(p[p.Length - 1], id + ".zip", StringComparison.OrdinalIgnoreCase);
        }

        // ---- diagnostics ----------------------------------------------------

        private const string PetUrlBase =
            "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/Companions/";
        private const string PackUrlBase =
            "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/packs/";
        private static readonly string SampleSha =
            new string('a', 64);
        private const string ModuleUrlBase =
            "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/modules-dist/";

        internal static bool SelfTest()
        {
            var report = new StringBuilder();
            bool ok = true;
            // The vocabulary every graded marker speaks (PASS:/FAIL: lines, a column-0 RESULT= line), so
            // tests/mutate-selftest-guards.py can score a mutation of this parser naming the check that fired.
            // This report used to write "CATALOG FAIL ..." lines and a closing catalog_parse= line, which no
            // harness could grade: a parser guard here could only be mutation-tested by hand (F288 was).
            void Check(string label, bool condition)
            {
                report.AppendLine((condition ? "PASS: " : "FAIL: ") + label);
                if (!condition) ok = false;
            }

            string validPet = "{ \"id\": \"fox\", \"name\": \"Fox\", \"author\": \"Michelle\", \"url\": \"" + PetUrlBase +
                "fox/animations.xml\", \"sha256\": \"" + SampleSha + "\", \"bytes\": 33556 }";
            string validPack = "{ \"id\": \"tech\", \"name\": \"Tech\", \"desc\": \"quips\", \"url\": \"" + PackUrlBase +
                "tech.txt\", \"sha256\": \"" + SampleSha + "\", \"bytes\": 308767, \"count\": 620, \"dataSchema\": 2 }";
            string validModule = "{ \"id\": \"fortunes\", \"name\": \"Fortunes\", \"desc\": \"Offline smart fortunes\", " +
                "\"version\": \"1.2.1\", \"url\": \"" + ModuleUrlBase + "fortunes.zip\", \"sha256\": \"" + SampleSha +
                "\", \"bytes\": 2048, \"permissions\": \"Speech, Storage\" }";
            Func<string, string, string, string> catalogOf = delegate (string companions, string packs, string modules)
            {
                return "{ \"version\": 1, \"packLicense\": \"NOASSERTION\", \"companions\": [ " + companions +
                       " ], \"packs\": [ " + packs + " ], \"modules\": [ " + modules + " ] }";
            };
            Func<string, string, string> moduleWithDescription = delegate (string id, string description)
            {
                return "{ \"id\": \"" + id + "\", \"name\": \"AgentFlow\", \"desc\": \"" + description +
                       "\", \"version\": \"1.5.0\", \"url\": \"" + ModuleUrlBase + id + ".zip\", \"sha256\": \"" +
                       SampleSha + "\", \"bytes\": 2048, \"permissions\": \"Storage\" }";
            };

            string validJson =
                "{ \"version\": 1, \"packLicense\": \"NOASSERTION\", " +
                "\"companions\": [ " + validPet + " ], " +
                // Two packs on purpose: the first inherits the root licence, the second declares its
                // own. Both paths ship, so both are parsed here rather than only the common one.
                "\"packs\": [ " + validPack + ", " +
                "{ \"id\": \"perl\", \"name\": \"Perl\", \"desc\": \"quips\", " +
                "\"license\": \"MIT\", \"url\": \"" + PackUrlBase +
                "perl.txt\", \"sha256\": \"" + SampleSha + "\", \"bytes\": 1024, " +
                "\"count\": 12, \"dataSchema\": 2 } ], " +
                "\"modules\": [ " + validModule + " ] }";
            // The catalog may list up to MaximumEntries packs, and a user can install all of them, so the
            // runtime file cap must not be lower -- when it was (512 listed vs 128 loadable), the overflow
            // was dropped silently on load and those packs just never spoke.
            // (Read into locals: comparing two consts folds to a constant and trips "unreachable code".)
            //
            // SCOPE: since F124 there is ONE FortunePackLoadPolicy. The Fortunes module compiles the host's
            // src\dotNet\Ai\FortunePackLoadPolicy.cs by source link rather than carrying a copy, so the
            // constant read here IS the cap that governs loading, and this check compares it against the
            // catalog entry cap directly. The source invariant in tests\runtime-hardening-selftest.ps1
            // asserts the link is present and that no copy has grown back inside the module (F124; it used
            // to compare two copies as numbers, which is what the F287 line describes). Until RA-244's
            // sweep this comment still said the governing cap was a module copy this process cannot see.
            int loadableFileCap = FortunePackLoadPolicy.MaximumFiles;
            int catalogEntryCap = MaximumEntries;
            Check("the pack file cap covers the catalog entry cap (" + loadableFileCap + " files, " +
                  catalogEntryCap + " entries)", loadableFileCap >= catalogEntryCap);

            try
            {
                RemoteCatalog catalog = Parse(validJson);
                Check("a valid catalog parses whole: one companion, two packs, one module with Speech and Storage, nothing refused (" +
                      catalog.Pets.Count + "/" + catalog.Packs.Count + "/" + catalog.Modules.Count + ", " +
                      catalog.Rejected.Count + " refused)",
                      catalog.Pets.Count == 1 && catalog.Packs.Count == 2 && catalog.Modules.Count == 1 &&
                      catalog.Rejected.Count == 0 &&
                      catalog.Modules[0].Permissions == (ModulePermissions.Speech | ModulePermissions.Storage));
                // A pack with no licence of its own inherits the root one; a pack that declares one
                // keeps it. Both halves are asserted, because getting the fallback backwards would
                // relicense the entire library from a single line of JSON without failing anything.
                Check("a pack with no licence inherits the root one, and one that declares its own keeps it (got '" +
                      (catalog.Packs.Count > 0 ? catalog.Packs[0].License : "") + "' and '" +
                      (catalog.Packs.Count > 1 ? catalog.Packs[1].License : "") + "')",
                      catalog.Packs.Count == 2 && catalog.Packs[0].License == "NOASSERTION" && catalog.Packs[1].License == "MIT");
            }
            catch (Exception ex)
            {
                Check("a valid catalog parses whole: it threw " + ex.GetType().Name + ": " + ex.Message, false);
            }

            // ONE BAD ENTRY IS REFUSED ALONE (feature/catalog-insight). Each case is a catalog holding one valid
            // companion, one valid pack and one valid module, plus the one entry under test. The entry must be
            // refused with the rule it broke, named the way a person reads it, and the three valid entries must
            // survive: these used to be "reject-case N was accepted" checks against a parse that threw for the
            // whole catalog, which could not tell which rule fired or what else was lost.
            //
            // The rule TEXT is what isolates each parser clause. The `../etc` pack used to be labelled "unsafe
            // id" while its URL check rejected it first, so deleting the parser's IsSafeId term left every
            // reject case green (F288); its rule now names the id, so that deletion turns it into a url refusal
            // and fails here, and `con` (an id the URL check accepts) still isolates the device-name rule.
            var refusals = new[]
            {
                new[] { "a companion with a malformed sha256", CatalogRejection.Companion,
                    "{ \"id\": \"fox2\", \"name\": \"Fox\", \"url\": \"" + PetUrlBase + "fox2/animations.xml\", " +
                    "\"sha256\": \"notahash\", \"bytes\": 33556 }",
                    "companion \"fox2\": sha256 is not 64 hex characters" },
                new[] { "a companion hosted off the repository", CatalogRejection.Companion,
                    "{ \"id\": \"fox2\", \"name\": \"Fox\", \"url\": \"https://evil.example.com/x/animations.xml\", " +
                    "\"sha256\": \"" + SampleSha + "\", \"bytes\": 10 }",
                    "companion \"fox2\": url is not this repository's Companions/fox2/animations.xml on raw.githubusercontent.com" },
                new[] { "a companion whose url names another id", CatalogRejection.Companion,
                    "{ \"id\": \"fox2\", \"name\": \"Fox\", \"url\": \"" + PetUrlBase + "notfox/animations.xml\", " +
                    "\"sha256\": \"" + SampleSha + "\", \"bytes\": 10 }",
                    "companion \"fox2\": url is not this repository's Companions/fox2/animations.xml on raw.githubusercontent.com" },
                new[] { "a companion name past its bound", CatalogRejection.Companion,
                    "{ \"id\": \"fox2\", \"name\": \"" + new string('n', 129) + "\", \"url\": \"" + PetUrlBase +
                    "fox2/animations.xml\", \"sha256\": \"" + SampleSha + "\", \"bytes\": 10 }",
                    "companion \"fox2\": name is 129 characters, the limit is 128" },
                new[] { "a pack whose id is a path", CatalogRejection.Pack,
                    "{ \"id\": \"../etc\", \"name\": \"x\", \"url\": \"" + PackUrlBase + "x.txt\", \"sha256\": \"" +
                    SampleSha + "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }",
                    "pack entry 2: id \"../etc\" is not a valid id" },
                new[] { "a pack whose id is a Windows device name", CatalogRejection.Pack,
                    "{ \"id\": \"con\", \"name\": \"x\", \"url\": \"" + PackUrlBase + "con.txt\", \"sha256\": \"" +
                    SampleSha + "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }",
                    "pack entry 2: id \"con\" is not a valid id" },
                new[] { "a pack with no byte count", CatalogRejection.Pack,
                    "{ \"id\": \"tech2\", \"name\": \"x\", \"url\": \"" + PackUrlBase + "tech2.txt\", \"sha256\": \"" +
                    SampleSha + "\", \"count\": 1, \"dataSchema\": 2 }",
                    "pack \"tech2\": bytes is missing or 0, it must be 1 to " + FortunePackLoadPolicy.MaximumFileBytes },
                // An EMPTY permission list is still malformed. An unrecognised NAME is not -- see below.
                new[] { "a module with an empty permission list", CatalogRejection.Module,
                    "{ \"id\": \"x\", \"name\": \"X\", \"version\": \"1.0\", \"url\": \"" + ModuleUrlBase + "x.zip\", " +
                    "\"sha256\": \"" + SampleSha + "\", \"bytes\": 10, \"permissions\": \"\" }",
                    "module \"x\": permissions is empty (a module that needs none lists None)" },
                new[] { "a module with a malformed permission list", CatalogRejection.Module,
                    "{ \"id\": \"x\", \"name\": \"X\", \"version\": \"1.0\", \"url\": \"" + ModuleUrlBase + "x.zip\", " +
                    "\"sha256\": \"" + SampleSha + "\", \"bytes\": 10, \"permissions\": \"Speech,,Storage\" }",
                    "module \"x\": permissions \"Speech,,Storage\" has an empty item" },
                // BUG-014, the outage itself: agentflow 1.5.0 published a 1049-character description.
                new[] { "the outage: a module description 25 characters past its bound", CatalogRejection.Module,
                    moduleWithDescription("agentflow", new string('d', 1049)),
                    "module \"agentflow\": description is 1049 characters, the limit is 1024" },
                new[] { "a module entry that is not an object, named by its position", CatalogRejection.Module,
                    "5",
                    "module entry 2: is not a JSON object" },
                new[] { "a module id used twice, named by the second one's position", CatalogRejection.Module,
                    validModule,
                    "module entry 2: id \"fortunes\" is already used by an earlier entry" },
            };
            foreach (string[] refusal in refusals)
            {
                string name = refusal[0], kind = refusal[1], entry = refusal[2], expected = refusal[3];
                string json = catalogOf(
                    kind == CatalogRejection.Companion ? validPet + ", " + entry : validPet,
                    kind == CatalogRejection.Pack ? validPack + ", " + entry : validPack,
                    kind == CatalogRejection.Module ? validModule + ", " + entry : validModule);
                try
                {
                    RemoteCatalog parsed = Parse(json);
                    string said = parsed.Rejected.Count == 1 ? parsed.Rejected[0].ToString() : parsed.Rejected.Count + " refused";
                    Check("refused alone, naming the entry and the rule: " + name + " (" + said + ")",
                          parsed.Rejected.Count == 1 && parsed.Rejected[0].Kind == kind &&
                          said.StartsWith(expected, StringComparison.Ordinal) &&
                          parsed.Pets.Count == 1 && parsed.Packs.Count == 1 && parsed.Modules.Count == 1 &&
                          parsed.Pets[0].Id == "fox" && parsed.Packs[0].Id == "tech" && parsed.Modules[0].Id == "fortunes");
                }
                catch (Exception ex)
                {
                    Check("refused alone, naming the entry and the rule: " + name + " (the whole catalog threw " +
                          ex.GetType().Name + ": " + ex.Message + ")", false);
                }
            }

            // ...and the bound itself, from the other side: 1024 is accepted, so the outage check above is about
            // the limit and not about a description of any length.
            try
            {
                RemoteCatalog atLimit = Parse(catalogOf(validPet, validPack,
                    validModule + ", " + moduleWithDescription("agentflow", new string('d', 1024))));
                Check("WITNESS a module description of exactly 1024 characters is offered (" +
                      atLimit.Modules.Count + " modules, " + atLimit.Rejected.Count + " refused)",
                      atLimit.Modules.Count == 2 && atLimit.Rejected.Count == 0);
                // The weekly checks' stamp decision (StartUp): a refused MODULE entry counts against the module
                // check and against nothing else.
                RemoteCatalog outage = Parse(catalogOf(validPet, validPack,
                    validModule + ", " + moduleWithDescription("agentflow", new string('d', 1049))));
                Check("a refused module entry counts against the module check and not the companion or pack checks (module " +
                      outage.RefusedCount(CatalogRejection.Module) + ", companion " + outage.RefusedCount(CatalogRejection.Companion) +
                      ", pack " + outage.RefusedCount(CatalogRejection.Pack) + ")",
                      outage.RefusedCount(CatalogRejection.Module) == 1 && outage.RefusedCount(CatalogRejection.Companion) == 0 &&
                      outage.RefusedCount(CatalogRejection.Pack) == 0);
                // The panel names the refused entry with what the catalog called it, and the row says which version
                // is not offered, so the refusal keeps the entry's name and version (sanitised).
                CatalogRejection outageEntry = outage.Rejected.Count == 1 ? outage.Rejected[0] : null;
                Check("a refused module entry keeps its name and version for the panel (" +
                      (outageEntry == null ? "none" : outageEntry.Name + " " + outageEntry.Version) + ")",
                      outageEntry != null && outageEntry.Name == "AgentFlow" && outageEntry.Version == "1.5.0");
            }
            catch (Exception ex)
            {
                Check("WITNESS a module description of exactly 1024 characters is offered: it threw " + ex.Message, false);
            }

            // What a refusal ECHOES from the catalog is sanitised: a bidi override, a bell and a quote in an id
            // reach the message as '?', '?' and an apostrophe, never as themselves.
            try
            {
                RemoteCatalog hostile = Parse(catalogOf(validPet, validPack,
                    validModule + ", { \"id\": \"evil\\u202Eid\\u0007\\\"x\", \"name\": \"X\", \"version\": \"1.0\", " +
                    "\"url\": \"" + ModuleUrlBase + "x.zip\", \"sha256\": \"" + SampleSha + "\", \"bytes\": 10, " +
                    "\"permissions\": \"Storage\" }"));
                string said = hostile.Rejected.Count == 1 ? hostile.Rejected[0].ToString() : "";
                Check("an id echoed into a refusal is sanitised: no bidi override, control character or bare quote (" +
                      Echo(said) + ")",
                      said.StartsWith("module entry 2: id \"evil?id?'x\" is not a valid id", StringComparison.Ordinal) &&
                      said.IndexOf('‮') < 0 && said.IndexOf('\u0007') < 0);
            }
            catch (Exception ex)
            {
                Check("an id echoed into a refusal is sanitised: it threw " + ex.Message, false);
            }

            // A list that is not a list is refused as a list, and the other two lists are unaffected. It used to
            // read as an empty list in silence.
            try
            {
                RemoteCatalog noList = Parse("{ \"version\": 1, \"companions\": [ " + validPet + " ], \"packs\": [ " +
                    validPack + " ], \"modules\": { \"id\": \"fortunes\" } }");
                string said = noList.Rejected.Count == 1 ? noList.Rejected[0].ToString() : noList.Rejected.Count + " refused";
                Check("a modules list that is not an array is refused as a list, and the companions and packs stay (" + said + ")",
                      said == "modules: the list is not a JSON array, so no module is offered" &&
                      noList.Pets.Count == 1 && noList.Packs.Count == 1 && noList.Modules.Count == 0 &&
                      noList.RefusedCount(CatalogRejection.Module) == 1);
            }
            catch (Exception ex)
            {
                Check("a modules list that is not an array is refused as a list: the whole catalog threw " + ex.Message, false);
            }

            // ---- lane feature/abi-pane-actions ----
            // WHAT A MODULE IS TOLD OF A REFUSAL (ICatalogListing, host 1.7.0; BACKLOG N-catalog-insight-05). Each rule of a
            // kind a module browses carries its own category, set beside the rule; a module entry's own rules stay Other.
            ModuleListingChecks(Check, catalogOf, validPet, validPack, validModule, moduleWithDescription);

            // STRUCTURAL failures still refuse the whole catalog, as a CatalogRejectedException naming the rule, so
            // a pane can say "reached but could not be read" rather than "couldn't reach".
            var tooMany = new StringBuilder();
            for (int i = 0; i <= MaximumEntries; i++) tooMany.Append(i == 0 ? "0" : ", 0");
            var structural = new[]
            {
                new[] { "a schema version this build does not read", "{ \"version\": 2, \"companions\": [], \"packs\": [] }",
                    "catalog.json is schema version 2, and this app reads version 1" },
                new[] { "a body that is not JSON", "<html>rate limited</html>", "catalog.json is not valid JSON (" },
                new[] { "a body that is JSON but not an object", "[ 1, 2 ]", "catalog.json is not a JSON object" },
                new[] { "a root licence past its bound",
                    "{ \"version\": 1, \"packLicense\": \"" + new string('l', 257) + "\", \"packs\": [] }",
                    "packLicense is 257 characters, the limit is 256" },
                new[] { "a list longer than the entry bound", "{ \"version\": 1, \"modules\": [ " + tooMany + " ] }",
                    "the catalog lists " + (MaximumEntries + 1) + " modules, and the limit is " + MaximumEntries },
            };
            foreach (string[] whole in structural)
            {
                string thrown = "(nothing thrown)";
                bool rejected = false;
                try { Parse(whole[1]); }
                catch (CatalogRejectedException ex) { rejected = ex.Message.StartsWith(whole[2], StringComparison.Ordinal); thrown = ex.Message; }
                catch (Exception ex) { thrown = ex.GetType().Name + ": " + ex.Message; }
                Check("the whole catalog is refused, as a refusal naming the rule: " + whole[0] + " (" + Echo(thrown) + ")", rejected);
            }
            // ...and the byte-level door every fetched catalog and --catalog-parse-file go through.
            var bytesCases = new[]
            {
                new KeyValuePair<string, byte[]>("catalog.json is not valid UTF-8 (", new byte[] { 0x7B, 0xFF, 0xFE, 0x7D }),
                new KeyValuePair<string, byte[]>("catalog.json is " + (MaximumCatalogBytes + 1) + " bytes, more than the " +
                    MaximumCatalogBytes + " bytes this app downloads", new byte[MaximumCatalogBytes + 1]),
            };
            foreach (KeyValuePair<string, byte[]> bytesCase in bytesCases)
            {
                string thrown = "(nothing thrown)";
                bool rejected = false;
                try { ParseBytes(bytesCase.Value); }
                catch (CatalogRejectedException ex) { rejected = ex.Message.StartsWith(bytesCase.Key, StringComparison.Ordinal); thrown = ex.Message; }
                catch (Exception ex) { thrown = ex.GetType().Name + ": " + ex.Message; }
                Check("the byte-level read refuses what the app could not download or decode (" + Echo(thrown) + ")", rejected);
            }

            // THE LAUNCH APP-VERSION CHECK'S READ. AppUpdateCheck.MaybeCheckAsync stamps whatever
            // FetchAppVersionAsync returns as the week's answer, so an unreadable catalog must be a refusal
            // there and never "" ("nothing newer"), or a catalog published broken would hide a release for a
            // week. An ABSENT app block is an answer (an older catalog) and stays "".
            var unreadableAppBlocks = new[] { "<html>rate limited</html>", "[ 1 ]", "{ \"app\": 5 }", "{ \"app\": { \"version\": 19.8 } }" };
            foreach (string unreadable in unreadableAppBlocks)
            {
                string thrown = "(returned \"" + Echo(ParseAppVersion(unreadable, false)) + "\" without refusing)";
                bool refusedRead = false;
                try { ParseAppVersion(unreadable, true); }
                catch (CatalogRejectedException ex) { refusedRead = true; thrown = ex.Message; }
                catch (Exception ex) { thrown = ex.GetType().Name + ": " + ex.Message; }
                Check("the launch app-version read refuses an unreadable catalog rather than reading it as nothing newer (" +
                      Echo(thrown) + ")", refusedRead);
            }
            string absentBlock = "(threw)";
            string presentBlock = "(threw)";
            try { absentBlock = ParseAppVersion("{ \"version\": 1, \"modules\": [] }", true); } catch { }
            try { presentBlock = ParseAppVersion("{ \"app\": { \"version\": \" 1.3.0 \" } }", true); } catch { }
            Check("WITNESS the launch app-version read answers \"\" for a catalog with no app block and the version for one with it (\"" +
                  absentBlock + "\", \"" + presentBlock + "\")", absentBlock == "" && presentBlock == "1.3.0");

            // A permission name this build does not know must NOT fail the catalog. It used to, and because
            // every catalog feature shares one fetch, the first release to add a flag silently took the
            // Modules pane, the weekly update check, pack browsing and the Pets gallery away from every
            // older host. The unknown flag is dropped from the flags and counted; the known ones survive. The
            // module's MinHostVersion does NOT refuse it: the floor policy keeps a new flag from raising the floor,
            // so the module loads here, and the pane says it asks for permissions this app cannot name (F-C09).
            try
            {
                string forwardCompatible =
                    "{ \"version\": 1, \"companions\": [], \"packs\": [], \"modules\": [ { \"id\": \"x\", " +
                    "\"name\": \"X\", \"version\": \"1.0\", \"url\": \"" + ModuleUrlBase +
                    "x.zip\", \"sha256\": \"" + SampleSha +
                    "\", \"bytes\": 10, \"permissions\": \"Speech, FromAFutureHost, Storage\" } ] }";
                RemoteCatalog forward = Parse(forwardCompatible);
                Check("an unknown permission name is dropped and the module kept with its known flags",
                      forward.Modules.Count == 1 && forward.Rejected.Count == 0 &&
                      forward.Modules[0].Permissions == (ModulePermissions.Speech | ModulePermissions.Storage));
                // ...and COUNTED (N-audit-1201-F-C09): the floor policy lets such a module load here, so the pane says it asks
                // for a permission this app cannot name. A name given twice is one permission; a known one is not counted.
                ModulePermissions twice;
                int twiceUnknown;
                bool twiceRead = TryParsePermissions("Speech, FromAFutureHost, fromafuturehost, AlsoNew", out twice, out twiceUnknown);
                Check("an unknown permission name is counted on the entry, so the pane can say the module asks for it (F-C09; " +
                      (forward.Modules.Count == 1 ? forward.Modules[0].UnknownPermissions.ToString() : "no entry") + ", " + twiceUnknown + ")",
                      forward.Modules.Count == 1 && forward.Modules[0].UnknownPermissions == 1 && twiceRead && twiceUnknown == 2 &&
                      twice == ModulePermissions.Speech);
            }
            catch (Exception ex)
            {
                Check("an unknown permission name is dropped and the module kept: the whole catalog threw " + ex.Message, false);
            }

            // THE WORDS (CatalogText): the two failure cases worded apart, the inner reason surfaced, the refusal
            // note naming its entries and whose fault it is.
            DateTime at = new DateTime(2026, 10, 6, 14, 32, 0);
            var refusedWhole = new CatalogRejectedException("catalog.json is not valid JSON (x)");
            var unreachable = new System.Net.Http.HttpRequestException("No such host is known. (raw.githubusercontent.com:443)");
            string refusedLine = CatalogText.FetchFailed(refusedWhole, at, "Check for modules online");
            string unreachableLine = CatalogText.FetchFailed(unreachable, at, "Check for modules online");
            Check("a catalog that was reached and refused says so, and says the fault is the published catalog's (" + refusedLine + ")",
                  refusedLine.StartsWith("✗ The catalog was reached at ", StringComparison.Ordinal) &&
                  refusedLine.Contains("but could not be read: catalog.json is not valid JSON (x). ") &&
                  refusedLine.Contains("not in your install"));
            Check("WITNESS a catalog that could not be reached says that, and points at the connection (" + unreachableLine + ")",
                  unreachableLine.StartsWith("✗ Couldn't reach the catalog at ", StringComparison.Ordinal) &&
                  unreachableLine.Contains(": No such host is known. (raw.githubusercontent.com:443). Check your connection") &&
                  !unreachableLine.Contains("was reached"));
            string answeredLine = CatalogText.FetchFailed(new System.Net.Http.HttpRequestException(
                "Response status code does not indicate success: 429 (Too Many Requests).", null,
                System.Net.HttpStatusCode.TooManyRequests), at, "Check for modules online");
            Check("a server that answered with an error status is not sent to check the connection (" + answeredLine + ")",
                  answeredLine.StartsWith("✗ Couldn't get the catalog at ", StringComparison.Ordinal) &&
                  answeredLine.Contains(": Response status code does not indicate success: 429 (Too Many Requests). The server answered") &&
                  !answeredLine.Contains("Check your connection"));
            Check("a refusal is still told apart when it arrives wrapped",
                  CatalogText.IsRefusal(new InvalidOperationException("outer", refusedWhole)) &&
                  !CatalogText.IsRefusal(new TimeoutException("Catalog download exceeded its end-to-end deadline.")) &&
                  !CatalogText.IsRefusal(new InvalidDataException("Downloaded content failed SHA-256 verification.")));
            string tls = CatalogText.Reason(new System.Net.Http.HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new IOException("The remote certificate is invalid because of errors in the certificate chain")));
            Check("a failure that only points at its inner exception takes the inner one's words (" + tls + ")",
                  tls == "The SSL connection could not be established: The remote certificate is invalid because of errors in the certificate chain");
            var five = new List<CatalogRejection>();
            for (int i = 0; i < 5; i++)
                five.Add(new CatalogRejection { Kind = CatalogRejection.Pack, Index = i, Id = "p" + i, Rule = "has no name" });
            string oneNote = CatalogText.Refused(five.GetRange(0, 1), at, "Check for modules online", 3);
            string fiveNote = CatalogText.Refused(five, at, "Check for modules online", 3);
            Check("the refusal note names the entry and the rule, and says it is the catalog's fault and not the install's (" + oneNote + ")",
                  oneNote.StartsWith("⚠ The catalog was read at ", StringComparison.Ordinal) &&
                  oneNote.Contains(", but 1 entry in it was published wrong and is not offered: pack \"p0\": has no name. ") &&
                  oneNote.Contains("not in your install"));
            Check("the refusal note lists three entries and counts the rest (" + fiveNote + ")",
                  fiveNote.Contains("5 entries in it were") && fiveNote.Contains("pack \"p2\": has no name; and 2 more") &&
                  !fiveNote.Contains("\"p3\""));
            // THE MODULES PANE'S PROBLEM PANEL (the owner's mockup M2): the case in its title, the rows, whose fault.
            Func<string, string> installed = delegate (string id) { return id == "agentflow" ? "1.4.2" : null; };
            var agentflowRefused = new CatalogRejection
            {
                Kind = CatalogRejection.Module, Index = 2, Id = "agentflow", Name = "AgentFlow", Version = "1.5.0",
                Rule = "description is 1049 characters, the limit is 1024",
            };
            CatalogProblem oneSkipped = CatalogText.ProblemForRefusals(
                new List<CatalogRejection> { agentflowRefused }, at, "when this pane opened", installed);
            string oneSkippedText = oneSkipped == null ? "(no panel)" : oneSkipped.ForCopy();
            Check("the panel for one skipped module names it with its name and version, the rule, when, and what keeps running (" +
                  Echo(oneSkippedText) + ")",
                  oneSkipped != null && oneSkipped.Warning &&
                  oneSkippedText.StartsWith("1 catalog entry was skipped; everything else works" + Environment.NewLine +
                      "Entry: module “agentflow” (AgentFlow 1.5.0)" + Environment.NewLine +
                      "Rule: description is 1049 characters, the limit is 1024" + Environment.NewLine + "When: Today at ",
                      StringComparison.Ordinal) &&
                  oneSkippedText.EndsWith(", when this pane opened." + Environment.NewLine +
                      "What this means: Published wrong, not your install. AgentFlow keeps running v1.4.2; its update appears once the entry is fixed.",
                      StringComparison.Ordinal));
            CatalogProblem notInstalled = CatalogText.ProblemForRefusals(
                new List<CatalogRejection> { agentflowRefused }, at, "when this pane opened", delegate { return null; });
            Check("the panel for a skipped module that is not installed says it is not offered until fixed (" +
                  Echo(notInstalled == null ? "" : notInstalled.ForLog()) + ")",
                  notInstalled != null && notInstalled.ForCopy().EndsWith(
                      "What this means: Published wrong, not your install. It is not offered until the entry is fixed; everything else in the catalog is.",
                      StringComparison.Ordinal));
            CatalogProblem fiveSkipped = CatalogText.ProblemForRefusals(five, at, "when this pane opened", installed);
            string fiveText = fiveSkipped == null ? "" : fiveSkipped.ForCopy();
            Check("the panel for five skipped entries lists three, counts the rest, and says none of it is the install's fault (" +
                  Echo(fiveSkipped == null ? "" : fiveSkipped.ForLog()) + ")",
                  fiveSkipped != null && fiveSkipped.Title == "5 catalog entries were skipped; everything else works" &&
                  fiveText.Contains("Entry: pack “p2”" + Environment.NewLine + "Rule: has no name" + Environment.NewLine +
                                    "And: 2 more, listed in the diagnostic log") &&
                  !fiveText.Contains("“p3”") && fiveText.Contains("Published wrong, not your install."));
            Check("WITNESS no refused entry, no panel",
                  CatalogText.ProblemForRefusals(new List<CatalogRejection>(), at, "x", installed) == null);
            CatalogProblem wholeRefused = CatalogText.ProblemForFailure(refusedWhole, at, "when this pane opened");
            CatalogProblem answered = CatalogText.ProblemForFailure(new System.Net.Http.HttpRequestException(
                "Response status code does not indicate success: 503 (Service Unavailable).", null,
                System.Net.HttpStatusCode.ServiceUnavailable), at, "when this pane opened");
            CatalogProblem notReached = CatalogText.ProblemForFailure(unreachable, at, "when this pane opened");
            Check("the panel for a catalog reached and refused is red, says nothing can be installed or updated, gives the rule and whose fault (" +
                  Echo(wholeRefused.ForLog()) + ")",
                  !wholeRefused.Warning &&
                  wholeRefused.Title == "The module catalog was refused, so nothing can be installed or updated right now" &&
                  wholeRefused.ForCopy().Contains(Environment.NewLine + "Rule: catalog.json is not valid JSON (x)" + Environment.NewLine) &&
                  wholeRefused.ForCopy().EndsWith("What this means: Published wrong, not your install. Nothing on this PC needs fixing; the next catalog publish clears it.",
                      StringComparison.Ordinal));
            Check("the panel for a server error status says GitHub answered, and not the connection (" + Echo(answered.ForLog()) + ")",
                  answered.Title == "Couldn't get the catalog" &&
                  answered.ForCopy().Contains("What failed: Response status code does not indicate success: 503 (Service Unavailable)") &&
                  answered.ForCopy().Contains("GitHub answered with an error, so your connection works"));
            Check("WITNESS the panel for a catalog never reached says so, and blames the connection or GitHub, not the catalog (" +
                  Echo(notReached.ForLog()) + ")",
                  !notReached.Warning && notReached.Title == "Couldn't reach the catalog" &&
                  notReached.ForCopy().Contains("What failed: No such host is known. (raw.githubusercontent.com:443)") &&
                  notReached.ForCopy().Contains("Your connection or GitHub, not the catalog and not your install.") &&
                  !notReached.ForCopy().Contains("Published wrong"));
            Check("an entry named by its position or a whole list reads as such in the panel (" +
                  CatalogText.EntryText(new CatalogRejection { Kind = CatalogRejection.Module, Index = 1, Id = "", Rule = "r" }) + "; " +
                  CatalogText.EntryText(new CatalogRejection { Kind = CatalogRejection.Module, Index = -1, Id = "", Rule = "r" }) + ")",
                  CatalogText.EntryText(new CatalogRejection { Kind = CatalogRejection.Module, Index = 1, Id = "", Rule = "r" }) == "module entry 2" &&
                  CatalogText.EntryText(new CatalogRejection { Kind = CatalogRejection.Module, Index = -1, Id = "", Rule = "r" }) == "the modules list");

            string echoed = CatalogText.Echo("a‮b​c\u0007\"" + new string('z', 50), 10);
            Check("Echo shows bidi, zero-width and control characters as '?', a quote as an apostrophe, and stops at its bound (" +
                  echoed + ")",
                  echoed == "a?b?c?'zzz…");
            // N-audit-1106-243: a well-formed pair (an emoji) is kept whole; a hidden code point above the BMP (a tag
            // character, plane 15 private use) and a lone surrogate still read as '?'; the bound never splits a pair.
            string emoji = char.ConvertFromUtf32(0x1F600);
            string echoedPairs = CatalogText.Echo("a" + emoji + "b" + char.ConvertFromUtf32(0xE0041) +
                                                  char.ConvertFromUtf32(0xF0000) + emoji.Substring(0, 1) + "c", 40);
            Check("Echo keeps a well-formed surrogate pair such as an emoji whole, and shows a tag character, private use above the BMP and a lone surrogate as '?' (" +
                  echoedPairs.Length + " chars)",
                  echoedPairs == "a" + emoji + "b???c");
            Check("Echo never splits a kept pair at its bound: it stops before a pair that does not fit, and keeps one that does",
                  CatalogText.Echo("abc" + emoji, 4) == "abc…" && CatalogText.Echo("abc" + emoji, 5) == "abc" + emoji);

            // THE LOCAL ENUMERATION, whose two entry points must agree.
            //
            // CompanionCatalog.EnumerateLocalIds skips the per-pet header read that EnumerateLocal
            // does -- a file open and a 32768-char decoded read each -- for the four callers that
            // discard every DisplayName. The safety argument is that the ID SET is unchanged, so it is
            // asserted rather than taken on trust.
            //
            // ON A SYNTHETIC CORPUS, because the installed one is EMPTY here: the `companions/`
            // directory beside the exe is created by the packaging step, so a dev build and CI both
            // have none. The first version of this check compared the two against that empty corpus,
            // agreed vacuously, and still reported PASS when the fast path was given a deliberately
            // divergent traversal. It is also the only way to cover an id present in BOTH roots,
            // which never occurs in the shipped corpus and is exactly where the two resolution orders
            // are known to disagree.
            string enumRoot = null;
            try
            {
                enumRoot = Path.Combine(Path.GetTempPath(),
                    "dp-enum-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string bundled = Path.Combine(enumRoot, "bundled");
                string library = Path.Combine(enumRoot, "library");
                foreach (string pair in new string[] { "bundled|alpha", "bundled|shared",
                                                       "library|zulu", "library|shared" })
                {
                    string[] parts = pair.Split('|');
                    string dir = Path.Combine(parts[0] == "bundled" ? bundled : library, parts[1]);
                    Directory.CreateDirectory(dir);
                    // A header whose petname differs per root, so a precedence change is visible in
                    // the FULL enumeration as well as in the id list.
                    File.WriteAllText(Path.Combine(dir, "animations.xml"),
                        "<?xml version=\"1.0\"?><animations><header><petname>" +
                        parts[0] + "-" + parts[1] + "</petname></header></animations>");
                }
                // A directory with no animations.xml must be ignored by BOTH paths.
                Directory.CreateDirectory(Path.Combine(library, "empty"));

                var full = new List<string>();
                string sharedName = null;
                foreach (CompanionCatalog.CompanionInfo info in
                         CompanionCatalog.EnumerateFrom(bundled, library, true))
                {
                    if (info.IsBuiltIn || string.IsNullOrEmpty(info.Id)) continue;
                    full.Add(info.Id);
                    if (string.Equals(info.Id, "shared", StringComparison.Ordinal)) sharedName = info.DisplayName;
                }
                List<string> idsOnly = CompanionCatalog.EnumerateIdsFrom(bundled, library);

                bool same = full.Count == idsOnly.Count;
                if (same)
                    for (int i = 0; i < full.Count; i++)
                        if (!string.Equals(full[i], idsOnly[i], StringComparison.Ordinal)) { same = false; break; }
                Check("the two local enumerations agree: [" + string.Join(",", full.ToArray()) + "] vs [" +
                      string.Join(",", idsOnly.ToArray()) + "]", same);
                // STATES THE DISCREPANCY, not a cause. This used to assert one explanation ("a
                // directory with no animations.xml must be ignored") and two of the three ways to
                // reach it have nothing to do with that: a flipped traversal order yields 2 and a
                // dropped seen-dedup yields 4. Listing what was found sends the reader to the
                // right place without guessing.
                Check("the synthetic corpus yields exactly alpha, shared, zulu (got " + full.Count + ": [" +
                      string.Join(",", full.ToArray()) + "]; if not, candidates are the bundled/library walk order, " +
                      "the seen-dedup, the animations.xml existence test, or the 256-pet cap)", full.Count == 3);
                // WHICH ROOT WINS for a duplicated id, pinned rather than left to drift. Bundled
                // first, because AddFrom walks bundled-then-library with a `seen` set.
                Check("for an id in both roots the BUNDLED copy wins (got '" + sharedName + "')",
                      sharedName == null || sharedName.IndexOf("bundled", StringComparison.Ordinal) >= 0);
            }
            catch (Exception ex)
            {
                Check("the two local enumerations agree: the comparison threw " + ex.Message, false);
            }
            finally
            {
                try { if (enumRoot != null && Directory.Exists(enumRoot)) Directory.Delete(enumRoot, true); }
                catch { }
            }

            // THE LIVE SMOKE TEST'S VERDICT ON A CATALOG (N-audit-1106-244), offline. A catalog offering nothing of a kind,
            // or one this build refused an entry of, fails --online-selftest before any download, naming why; it used to
            // pass with nothing verified. WITNESS: a catalog offering one of each and refusing nothing passes.
            try
            {
                string whole = OnlineCatalogProblem(Parse(catalogOf(validPet, validPack, validModule)));
                Check("online verdict: WITNESS a catalog offering a companion, a pack and a module and refusing nothing passes (" +
                      (whole ?? "no problem") + ")", whole == null);
                string empty = OnlineCatalogProblem(Parse(catalogOf("", "", "")));
                Check("online verdict: a catalog that offers nothing fails, naming each kind (" + empty + ")",
                      empty == "offers no companion, no pack, no module");
                string noModule = OnlineCatalogProblem(Parse(catalogOf(validPet, validPack, "")));
                Check("online verdict: a catalog with no module fails (" + noModule + ")", noModule == "offers no module");
                string refusedOnly = OnlineCatalogProblem(Parse(catalogOf(validPet, validPack + ", 5", validModule)));
                Check("online verdict: a catalog with a refused entry fails, naming it (" + refusedOnly + ")",
                      refusedOnly != null && refusedOnly.StartsWith("refused 1 entry, first pack entry 2: ", StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                Check("online verdict: the verdict threw " + ex.GetType().Name + ": " + ex.Message, false);
            }

            // ---- lane bl/c: a companion's tick variant (N-shipped-shimeji-tick-01) ----
            CatalogTickVariantSelfTest.Run(Check, note => report.AppendLine(note));

            report.AppendLine("catalog_parse=" + (ok ? "PASS" : "FAIL"));
            report.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "dp-catalog-selftest.txt");
                File.WriteAllText(path, report.ToString());
            }
            catch { }
            // To stdout as well, the hardening self-test's shape (F348): a red run's FAIL lines then reach the
            // runner's log, not only %TEMP%.
            Console.Out.Write(report.ToString());
            return ok;
        }

        /// <summary>A refusal or exception text shown inside a self-test label: one line, bounded.</summary>
        private static string Echo(string text)
        {
            return CatalogText.Echo((text ?? "").Replace("\r", " ").Replace("\n", " "), 200);
        }

        /// <summary>
        /// Lane feature/abi-pane-actions (BACKLOG N-catalog-insight-05): the category each rule of a module-browsable
        /// kind is refused under, and what <see cref="CatalogForModules.ListingFrom"/> hands a module: the offered list,
        /// and the refused entries of the kind as id, position and category, nothing of the catalog's own text.
        /// </summary>
        private static void ModuleListingChecks(Action<string, bool> check, Func<string, string, string, string> catalogOf,
            string validPet, string validPack, string validModule, Func<string, string, string> moduleWithDescription)
        {
            Func<string, string> pack = delegate (string fields)
            {
                return "{ \"id\": \"p2\", \"name\": \"P\", \"url\": \"" + PackUrlBase + "p2.txt\", \"sha256\": \"" + SampleSha +
                       "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2" + fields + " }";
            };
            Func<string, string> pet = delegate (string fields)
            {
                return "{ \"id\": \"c2\", \"name\": \"C\", \"url\": \"" + PetUrlBase + "c2/animations.xml\", \"sha256\": \"" +
                       SampleSha + "\", \"bytes\": 10" + fields + " }";
            };
            // Each case breaks ONE rule of an otherwise valid entry; the two helpers add a field the base entry lacks.
            var cases = new[]
            {
                new object[] { "a pack entry that is not an object", CatalogRejection.Pack, "5", CatalogRefusalReason.Unreadable },
                new object[] { "a pack whose id is a path", CatalogRejection.Pack,
                    "{ \"id\": \"../etc\", \"name\": \"x\", \"url\": \"" + PackUrlBase + "x.txt\", \"sha256\": \"" + SampleSha +
                    "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }", CatalogRefusalReason.BadId },
                new object[] { "a pack id used twice", CatalogRejection.Pack, validPack, CatalogRefusalReason.DuplicateId },
                new object[] { "a pack with no name", CatalogRejection.Pack,
                    "{ \"id\": \"p2\", \"name\": \"\", \"url\": \"" + PackUrlBase + "p2.txt\", \"sha256\": \"" + SampleSha +
                    "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }", CatalogRefusalReason.BadText },
                new object[] { "a pack description past its bound", CatalogRejection.Pack,
                    pack(", \"desc\": \"" + new string('d', 1025) + "\""), CatalogRefusalReason.BadText },
                new object[] { "a pack in a data format this app does not read", CatalogRejection.Pack,
                    "{ \"id\": \"p2\", \"name\": \"P\", \"url\": \"" + PackUrlBase + "p2.txt\", \"sha256\": \"" + SampleSha +
                    "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 3 }", CatalogRefusalReason.UnsupportedFormat },
                new object[] { "a pack with a malformed sha256", CatalogRejection.Pack,
                    "{ \"id\": \"p2\", \"name\": \"P\", \"url\": \"" + PackUrlBase + "p2.txt\", \"sha256\": \"notahash\", " +
                    "\"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }", CatalogRefusalReason.BadChecksum },
                new object[] { "a pack hosted off the repository", CatalogRejection.Pack,
                    "{ \"id\": \"p2\", \"name\": \"P\", \"url\": \"https://evil.example.com/packs/p2.txt\", \"sha256\": \"" +
                    SampleSha + "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }", CatalogRefusalReason.UntrustedAddress },
                new object[] { "a pack with no line count", CatalogRejection.Pack,
                    "{ \"id\": \"p2\", \"name\": \"P\", \"url\": \"" + PackUrlBase + "p2.txt\", \"sha256\": \"" + SampleSha +
                    "\", \"bytes\": 10, \"dataSchema\": 2 }", CatalogRefusalReason.OutOfBounds },
                new object[] { "a companion name past its bound", CatalogRejection.Companion,
                    "{ \"id\": \"c2\", \"name\": \"" + new string('n', 129) + "\", \"url\": \"" + PetUrlBase +
                    "c2/animations.xml\", \"sha256\": \"" + SampleSha + "\", \"bytes\": 10 }", CatalogRefusalReason.BadText },
                new object[] { "a companion with no byte count", CatalogRejection.Companion,
                    "{ \"id\": \"c2\", \"name\": \"C\", \"url\": \"" + PetUrlBase + "c2/animations.xml\", \"sha256\": \"" +
                    SampleSha + "\" }", CatalogRefusalReason.OutOfBounds },
                new object[] { "a companion with too many animations", CatalogRejection.Companion,
                    pet(", \"animations\": " + (MaximumCountedItems + 1)), CatalogRefusalReason.OutOfBounds },
                new object[] { "a companion with a malformed sha256", CatalogRejection.Companion,
                    "{ \"id\": \"c2\", \"name\": \"C\", \"url\": \"" + PetUrlBase + "c2/animations.xml\", \"sha256\": \"x\", " +
                    "\"bytes\": 10 }", CatalogRefusalReason.BadChecksum },
                new object[] { "a companion hosted off the repository", CatalogRejection.Companion,
                    "{ \"id\": \"c2\", \"name\": \"C\", \"url\": \"https://evil.example.com/c2/animations.xml\", \"sha256\": \"" +
                    SampleSha + "\", \"bytes\": 10 }", CatalogRefusalReason.UntrustedAddress },
                new object[] { "a companion id used twice", CatalogRejection.Companion, validPet, CatalogRefusalReason.DuplicateId },
                // A module entry's own rules have no category (no module browses modules); its id rules do.
                new object[] { "a module entry's own rule (a description past its bound)", CatalogRejection.Module,
                    moduleWithDescription("agentflow", new string('d', 1049)), CatalogRefusalReason.Other },
            };
            foreach (object[] c in cases)
            {
                string name = (string)c[0], kind = (string)c[1], entry = (string)c[2];
                var expected = (CatalogRefusalReason)c[3];
                string got;
                bool good = false;
                try
                {
                    RemoteCatalog parsed = Parse(catalogOf(
                        kind == CatalogRejection.Companion ? validPet + ", " + entry : validPet,
                        kind == CatalogRejection.Pack ? validPack + ", " + entry : validPack,
                        kind == CatalogRejection.Module ? validModule + ", " + entry : validModule));
                    got = parsed.Rejected.Count == 1 ? parsed.Rejected[0].Category + " (" + Echo(parsed.Rejected[0].ToString()) + ")"
                                                     : parsed.Rejected.Count + " refused";
                    good = parsed.Rejected.Count == 1 && parsed.Rejected[0].Kind == kind && parsed.Rejected[0].Category == expected;
                }
                catch (Exception ex) { got = "threw " + ex.GetType().Name + ": " + ex.Message; }
                check("abi-pane-actions: a refusal carries its rule's category: " + name + " is " + expected + " (got " + got + ")", good);
            }

            // THE LISTING. Packs: one offered, then a pack off the repository at position 2, a non-object at 3, a path id at 4.
            // Companions: one offered, then the same id again at position 2.
            try
            {
                RemoteCatalog read = Parse(catalogOf(
                    validPet + ", " + validPet,
                    validPack + ", " + "{ \"id\": \"comp\", \"name\": \"Computers\", \"url\": \"https://evil.example.com/comp.txt\", " +
                    "\"sha256\": \"" + SampleSha + "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }, 5, " +
                    "{ \"id\": \"../etc\", \"name\": \"x\", \"url\": \"" + PackUrlBase + "x.txt\", \"sha256\": \"" + SampleSha +
                    "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }",
                    validModule + ", " + moduleWithDescription("agentflow", new string('d', 1049))));
                CatalogListing packs = CatalogForModules.ListingFrom(read, CatalogKinds.Pack);
                string packsSaid = DescribeListing(packs);
                check("abi-pane-actions: a module's pack listing offers what the catalog offers and names each refused pack by id, position and category (" +
                      packsSaid + ")",
                      packsSaid == "offered tech; refused comp@2 UntrustedAddress, @3 Unreadable, @4 BadId" &&
                      packs.Items[0].Name == "Tech" && packs.Items[0].Count == 620 && packs.Items[0].Bytes == 308767);
                CatalogListing pets = CatalogForModules.ListingFrom(read, "PET");
                string petsSaid = DescribeListing(pets);
                check("abi-pane-actions: a module's companion listing names only refused companions, and the kind is read ignoring case (" +
                      petsSaid + ")",
                      petsSaid == "offered fox; refused @2 DuplicateId" && pets.Items[0].Group == "Michelle");
                CatalogListing unknown = CatalogForModules.ListingFrom(read, "module");
                check("abi-pane-actions: WITNESS an unknown kind lists nothing offered and nothing refused (" + DescribeListing(unknown) + ")",
                      unknown.Items != null && unknown.Refused != null && unknown.Items.Count == 0 && unknown.Refused.Count == 0);

                RemoteCatalog noPackList = Parse("{ \"version\": 1, \"companions\": [ " + validPet + " ], \"packs\": { \"id\": \"tech\" } }");
                string noListSaid = DescribeListing(CatalogForModules.ListingFrom(noPackList, CatalogKinds.Pack));
                check("abi-pane-actions: a pack list that is not a list reaches a module as one refusal of the whole list (" + noListSaid + ")",
                      noListSaid == "offered nothing; refused @0 ListUnreadable");
            }
            catch (Exception ex)
            {
                check("abi-pane-actions: a module's pack listing: it threw " + ex.GetType().Name + ": " + ex.Message, false);
            }

            // NEVER THE CATALOG'S OWN TEXT. The refusal a module gets has exactly three members, none of them free text; an
            // id the parser refused never crosses (its echo is in the rule, which stays in the host); and an id is checked
            // again on the way out, so a refusal recorded with an unsafe id by any later code is still not handed over.
            var members = new List<string>();
            foreach (System.Reflection.PropertyInfo property in typeof(RefusedCatalogItem).GetProperties())
                members.Add(property.Name + ":" + property.PropertyType.Name);
            members.Sort(StringComparer.Ordinal);
            string shape = string.Join(", ", members.ToArray());
            check("abi-pane-actions: a module's refused entry is an id, a position and a category, and nothing that can hold catalog text (" +
                  shape + ")", shape == "Id:String, Position:Int32, Reason:CatalogRefusalReason");
            try
            {
                RemoteCatalog hostile = Parse(catalogOf(validPet,
                    validPack + ", { \"id\": \"evil\\u202Eid\", \"name\": \"Evil\\u202E\", \"url\": \"" + PackUrlBase + "x.txt\", " +
                    "\"sha256\": \"" + SampleSha + "\", \"bytes\": 10, \"count\": 1, \"dataSchema\": 2 }", validModule));
                CatalogListing seen = CatalogForModules.ListingFrom(hostile, CatalogKinds.Pack);
                check("abi-pane-actions: a pack refused for its id reaches a module with no id at all, only its position (" + DescribeListing(seen) + ")",
                      seen.Refused.Count == 1 && seen.Refused[0].Id == "" && seen.Refused[0].Position == 2 &&
                      seen.Refused[0].Reason == CatalogRefusalReason.BadId);
            }
            catch (Exception ex)
            {
                check("abi-pane-actions: a pack refused for its id reaches a module with no id: it threw " + ex.Message, false);
            }
            var forged = new RemoteCatalog();
            forged.Rejected.Add(new CatalogRejection { Kind = CatalogRejection.Pack, Index = 0, Id = "..\\x", Rule = "r", Category = CatalogRefusalReason.Other });
            forged.Rejected.Add(new CatalogRejection { Kind = CatalogRejection.Pack, Index = 1, Id = "fine-id", Rule = "r", Category = CatalogRefusalReason.Other });
            string forgedSaid = DescribeListing(CatalogForModules.ListingFrom(forged, CatalogKinds.Pack));
            check("abi-pane-actions: an unsafe id recorded on a refusal is withheld on the way to a module, a safe one kept (" + forgedSaid + ")",
                  forgedSaid == "offered nothing; refused @1 Other, fine-id@2 Other");
        }

        /// <summary>A module listing in one line for a self-test label: "offered a, b; refused id@2 Reason, @3 Reason".</summary>
        private static string DescribeListing(CatalogListing listing)
        {
            if (listing == null) return "(null)";
            var offered = new List<string>();
            if (listing.Items != null) foreach (CatalogItem item in listing.Items) offered.Add(item.Id);
            var refused = new List<string>();
            if (listing.Refused != null)
                foreach (RefusedCatalogItem item in listing.Refused)
                    refused.Add((item.Id ?? "") + "@" + item.Position + " " + item.Reason);
            return "offered " + (offered.Count == 0 ? "nothing" : string.Join(", ", offered.ToArray())) +
                   (refused.Count == 0 ? "" : "; refused " + string.Join(", ", refused.ToArray()));
        }

        /// <summary>
        /// What makes a fetched live catalog a failed smoke test before any download (N-audit-1106-244), or null. The
        /// test verifies the first pet and the first pack, so a catalog that offers none of a kind verified nothing and
        /// used to pass; a kind with nothing offered fails it, modules included, and so does any entry this build
        /// refused, since the published catalog and the build that reads it must agree (the refusal is named). Pure, so
        /// the offline --catalog-selftest drives it.
        /// </summary>
        internal static string OnlineCatalogProblem(RemoteCatalog catalog)
        {
            if (catalog == null) return "no catalog";
            var missing = new List<string>();
            if (catalog.Pets.Count == 0) missing.Add("companion");
            if (catalog.Packs.Count == 0) missing.Add("pack");
            if (catalog.Modules.Count == 0) missing.Add("module");
            string problem = missing.Count == 0 ? null : "offers no " + string.Join(", no ", missing.ToArray());
            if (catalog.Rejected.Count > 0)
                problem = (problem == null ? "" : problem + "; ") + "refused " + catalog.Rejected.Count + " entr" +
                          (catalog.Rejected.Count == 1 ? "y" : "ies") + ", first " + catalog.Rejected[0];
            return problem;
        }

        /// <summary>
        /// Live smoke test (network): fetch the real catalog, judge it (<see cref="OnlineCatalogProblem"/>), then
        /// download-and-verify the first pet and first pack through the actual app code path. Not wired into the
        /// offline test suites.
        /// </summary>
        internal static bool OnlineSelfTest()
        {
            var report = new StringBuilder();
            bool ok = true;
            try
            {
                RemoteCatalog catalog = FetchAsync(CancellationToken.None)
                    .GetAwaiter().GetResult();
                report.AppendLine("fetched pets=" + catalog.Pets.Count +
                    " packs=" + catalog.Packs.Count + " modules=" + catalog.Modules.Count +
                    " refused=" + catalog.Rejected.Count);
                string problem = OnlineCatalogProblem(catalog);
                if (problem != null)
                {
                    ok = false;
                    report.AppendLine("ONLINE CATALOG: " + problem);
                }

                if (catalog.Pets.Count > 0)
                {
                    CatalogCompanion pet = catalog.Pets[0];
                    byte[] bytes = DownloadVerifiedAsync(
                        pet.Url, pet.Sha256, CompanionXmlValidator.MaximumXmlBytes,
                        CancellationToken.None).GetAwaiter().GetResult();
                    XmlData.RootNode root;
                    string parseError;
                    bool valid = CompanionXmlValidator.TryParse(
                        SecureDownload.DecodeUtf8(bytes), out root, out parseError);
                    ok = ok && valid;
                    report.AppendLine("pet " + pet.Id + " verified bytes=" + bytes.Length +
                        " valid=" + valid + (valid ? "" : " err=" + parseError));
                }

                if (catalog.Packs.Count > 0)
                {
                    CatalogPack pack = catalog.Packs[0];
                    byte[] bytes = DownloadVerifiedAsync(
                        pack.Url, pack.Sha256, FortunePackLoadPolicy.MaximumFileBytes,
                        CancellationToken.None).GetAwaiter().GetResult();
                    report.AppendLine("pack " + pack.Id + " verified bytes=" + bytes.Length);
                }
            }
            catch (Exception ex)
            {
                ok = false;
                report.AppendLine("ONLINE EXC: " + ex.GetType().Name + ": " + ex.Message);
            }
            try
            {
                File.WriteAllText(
                    Path.Combine(Path.GetTempPath(), "dp-online-selftest.txt"),
                    "online=" + (ok ? "PASS" : "FAIL") + "\r\n" + report);
            }
            catch { }
            return ok;
        }
    }
}
