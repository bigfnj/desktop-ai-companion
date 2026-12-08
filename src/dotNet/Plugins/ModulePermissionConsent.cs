using System;
using System.Collections.Generic;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// What a module update is asking for that the installed copy did not have.
    ///
    /// WHY THIS EXISTS. `ModulePermissions`' own doc block says: "The Modules pane shows declared
    /// permissions BEFORE a download, and a module that later widens its set re-prompts rather than
    /// widening silently, so the flag is the only place a user can see this coming." That sentence is
    /// the load-bearing justification for the entire permission model -- the model is disclosure, not
    /// containment, so the disclosure has to keep being true after install or it buys nothing.
    ///
    /// It had no implementation. Found by an audit on 2026-09-17: the "wants: ..." line was rendered
    /// only on the pre-install row, the installed row showed a version and three buttons, and neither
    /// the update path nor the background scan compared permission sets. A repo-wide grep for
    /// "re-prompt" hit that comment and nothing else. So an update could have taken a module from
    /// "wants: Speech, Storage" to "wants: Speech, Storage, AgentTranscripts" -- the most sensitive
    /// read in the application -- with no more ceremony than a version bump.
    ///
    /// The comparison is pure and lives here rather than inline in the pane for the reason
    /// ModuleUpdateScan gives for the version rule: a second opinion about what counts as "wider" is
    /// how a prompt and a badge drift apart. Nothing about it needs a window, so it is asserted as a
    /// table in --hardening-selftest.
    /// </summary>
    internal static class ModulePermissionConsent
    {
        /// <summary>
        /// The flags <paramref name="offered"/> declares that <paramref name="installed"/> did not.
        /// `None` when the update asks for nothing new, which is the overwhelmingly common case and
        /// must stay silent -- a prompt on every update would train the user to click through it.
        ///
        /// Deliberately one-directional. A module that DROPS a permission is strictly less alarming
        /// than one that adds one, and prompting about a narrowing would be the same click-through
        /// tax for no information.
        /// </summary>
        internal static ModulePermissions NewlyRequested(ModulePermissions installed, ModulePermissions offered)
        {
            return offered & ~installed;
        }

        /// <summary>
        /// The flags as a comma-separated list of their declared names, for a consent prompt.
        ///
        /// Enumerates the enum rather than calling ToString() on the value: a flags enum renders an
        /// unknown bit as a NUMBER, and a prompt that asks the user to approve "4096" is worse than
        /// no prompt. An unknown bit is possible here -- a catalog written by a newer host -- though
        /// RemoteCatalog.TryParsePermissions drops those names before they reach this far.
        /// </summary>
        internal static string Describe(ModulePermissions flags)
        {
            var parts = new List<string>();
            foreach (ModulePermissions flag in Enum.GetValues(typeof(ModulePermissions)))
                if (flag != ModulePermissions.None && (flags & flag) == flag) parts.Add(flag.ToString());
            return parts.Count > 0 ? string.Join(", ", parts.ToArray()) : "";
        }

        /// <summary>
        /// The prompt body for an update that widens its set. Built here so the sentence is asserted
        /// with the comparison: a correct diff behind a message that does not say what changed is
        /// still a silent widening as far as the reader is concerned.
        /// </summary>
        internal static string PromptText(string displayName, string version, ModulePermissions added)
        {
            return PromptText(displayName, version, added, 0);
        }

        /// <summary>
        /// As above, with <paramref name="unknownAdded"/> permissions the catalog entry declares by names this app cannot name
        /// (N-audit-1201-F-C09): RemoteCatalog drops such a name from the flags and counts it, and the question counts it
        /// too, since the floor policy lets a module that declares a newer flag load on a host one release behind.
        ///
        /// THE ENFORCED FLAGS ARE SAID TO BE ENFORCED (N-audit-1201-F-C05). The sentence about the rest closed every prompt
        /// that did not add ClaudeCodeSignIn with "Nothing in the app enforces these", also for Audio, Network, Voice and
        /// Companions, which the host gates on the declared flag (CompanionHost.ModuleDeclares) and the pane's own tooltip
        /// calls enforced (ModulesPaneControl.EnforcedPermissions). Those now get their own sentence; the disclosure-only
        /// flags keep their words, and a prompt adding only those reads exactly as it did.
        /// </summary>
        internal static string PromptText(string displayName, string version, ModulePermissions added, int unknownAdded)
        {
            string name = string.IsNullOrEmpty(displayName) ? "This module" : displayName;
            // The one flag the app DOES enforce on its own store (ClaudeCodeSignIn, host 1.8.0) gets its own sentence, and
            // a yes is the user's grant of it (ModulesPaneControl.ConfirmUpdatePermissions records it). The sentence about
            // the rest keeps its words when that flag is not asked for, and names "the others" when it is.
            bool signIn = (added & ModulePermissions.ClaudeCodeSignIn) == ModulePermissions.ClaudeCodeSignIn;
            // Names this app cannot name are never "new" or "old" (UnknownToDisclose): with none of the known flags new, the
            // opening says only that the build declares them.
            string opening = added == ModulePermissions.None && unknownAdded > 0
                ? " declares permissions this version of the app cannot name:"
                : " is asking for access it did not have before:";
            string body = name + " v" + (version ?? "?") + opening
                          + Environment.NewLine + Environment.NewLine
                          + "    " + Listed(added, unknownAdded)
                          + Environment.NewLine + Environment.NewLine;
            if (signIn)
                body += SignInGrantSentence(name) + Environment.NewLine + Environment.NewLine;
            body += Enforcement(name + " v" + (version ?? "?"), added, signIn, unknownAdded, true);
            return body + (signIn ? "Update, and allow it?" : "Update anyway?");
        }

        /// <summary>
        /// The question a failed module's Reinstall asks before it downloads anything (N-audit-1201-F-C02): every flag the
        /// catalog's build declares, since a build that failed to load reports none to compare with and the one installed
        /// may be several versions behind. A yes records no grant of the shared sign-in, unlike an update's: the user may
        /// have revoked it, and a grant given before is kept by the reinstall as it was.
        /// </summary>
        internal static string ReinstallPromptText(string displayName, string version, ModulePermissions declared, int unknownDeclared)
        {
            string name = string.IsNullOrEmpty(displayName) ? "This module" : displayName;
            string build = name + " v" + (version ?? "?");
            bool signIn = (declared & ModulePermissions.ClaudeCodeSignIn) == ModulePermissions.ClaudeCodeSignIn;
            string body = "Reinstall puts the catalog's " + build + " in place of the copy that failed to load. It declares:"
                          + Environment.NewLine + Environment.NewLine
                          + "    " + Listed(declared, unknownDeclared)
                          + Environment.NewLine + Environment.NewLine;
            if (signIn)
                body += "The app enforces ClaudeCodeSignIn: " + name + " gets the shared Claude Code sign-in only while you allow it. " +
                        "Reinstalling allows nothing; an Allow you gave it before still stands, and Revoke sign-in on its row takes it back." +
                        Environment.NewLine + Environment.NewLine;
            body += Enforcement(build, declared, signIn, unknownDeclared, false);
            return body + "Reinstall?";
        }

        /// <summary>
        /// How many permission names an update question discloses for a catalog entry that declares
        /// <paramref name="offeredUnknown"/> names this app cannot name (N-audit-1201-F-C09, the review's third point): ALL of
        /// them, every time. The installed copy holds such a flag only as a bit this app has no name for, and the catalog
        /// holds only the name, so nothing ties one to the other: an equal count of each proves nothing, since one new name
        /// can take the place of a different old one. Subtracting the installed copy's unnamed bits (the first version of
        /// this) skipped the question on exactly that replacement, and understated a mixed update. Pure.
        /// </summary>
        internal static int UnknownToDisclose(int offeredUnknown)
        {
            return Math.Max(0, offeredUnknown);
        }

        /// <summary>The flags by name, then the count of names this app cannot name, for the indented line of a question and
        /// for the pane's status line when a question is declined.</summary>
        internal static string Listed(ModulePermissions flags, int unknown)
        {
            string named = Describe(flags);
            if (unknown <= 0) return named;
            return (named.Length > 0 ? named + ", and " : "") + UnknownPermissionsPhrase(unknown);
        }

        /// <summary>"1 permission this version of the app cannot name" (N-audit-1201-F-C09): the catalog row's words too.</summary>
        internal static string UnknownPermissionsPhrase(int unknown)
        {
            return unknown + (unknown == 1 ? " permission" : " permissions") + " this version of the app cannot name";
        }

        /// <summary>What the question says about who enforces <paramref name="flags"/>, ClaudeCodeSignIn aside (its own
        /// sentence comes first): the verbs the host gates as enforced, the rest as statements, and the names it cannot read,
        /// which an update question (<paramref name="againstInstalled"/>) also says it cannot compare with the installed copy.</summary>
        private static string Enforcement(string build, ModulePermissions flags, bool signIn, int unknown, bool againstInstalled)
        {
            ModulePermissions enforcedOnVerbs = flags & DesktopAICompanion.Wpf.ModulesPaneControl.EnforcedPermissions & ~ModulePermissions.ClaudeCodeSignIn;
            ModulePermissions declarative = flags & ~DesktopAICompanion.Wpf.ModulesPaneControl.EnforcedPermissions;
            string text = "";
            if (enforcedOnVerbs != ModulePermissions.None)
            {
                bool one = Describe(enforcedOnVerbs).IndexOf(',') < 0;
                text += "The app enforces " + Describe(enforcedOnVerbs) + " on its own verbs: " + build + " may use " +
                        (one ? "it" : "them") + ", where a module that does not declare " + (one ? "it" : "them") + " is refused. ";
            }
            if (declarative != ModulePermissions.None)
                text += signIn || enforcedOnVerbs != ModulePermissions.None
                    ? "Nothing in the app enforces the others, so they are a statement of what the module does. "
                    : "Nothing in the app enforces these, so they are a statement of what the module does rather than a restriction on what it can do. ";
            // No promise about updating the app (N-modules-consent-update-assurance-01): the catalog is read from master, so it
            // can name a flag before any released host defines it, and this question knows only the count, not whether a
            // newer host exists or would name these. It says what this version cannot tell, and nothing about a later one.
            if (unknown > 0)
                text += "This version of the app cannot say what " + (unknown == 1 ? "the one it cannot name allows" : "the ones it cannot name allow") +
                        (againstInstalled
                            ? ", or whether the installed copy already had " + (unknown == 1 ? "it" : "them") + ", so it asks about " +
                              (unknown == 1 ? "it" : "them") + " at every update"
                            : "") +
                        ". ";
            return text;
        }

        /// <summary>What a grant of the shared Claude Code sign-in allows, said the same way by the update question and by
        /// the Allow on a module's row (<see cref="GrantPromptText"/>): reading, replacing and removing the one token every
        /// allowed module's Claude Code calls run on. The review of 2026-10-29 asked for the cross-module effect to be on
        /// the screen, since the flag's name alone does not say it.</summary>
        internal static string SignInGrantSentence(string name)
        {
            string who = string.IsNullOrEmpty(name) ? "This module" : name;
            return "ClaudeCodeSignIn lets " + who + " read, replace and remove the Claude Code sign-in token the app keeps for"
                   + " every module you allow, which their Claude Code calls run on. The app enforces this one: " + who
                   + " gets the token only while you allow it, and you can take that back on its row in Settings, Modules.";
        }

        /// <summary>The start question's words (SignInGrantQuestion, host 1.8.0): the grant sentence's three facts, what the
        /// module may do, to which token, and where to change it, in the 240 characters a question card holds; the
        /// sentence itself is longer than that.</summary>
        internal static string StartQuestionText(string displayName)
        {
            string who = string.IsNullOrEmpty(displayName) ? "This module" : displayName;
            return "Allow " + who + " to use the shared Claude Code sign-in? It could then read, replace and remove the one token " +
                   "the app keeps for the modules you allow. You can change this on its row in Settings, Modules.";
        }

        /// <summary>The second card when an Allow on the start question could not be recorded (SignInGrantQuestion.RetryFor).
        /// SetGrant answers false for a grants record it could not read (kept byte for byte, P3-15) or a lock it waited out,
        /// as well as a write that failed, so the card names all three in the Modules pane's words (N-audit-host-02).</summary>
        internal static string RetryQuestionText(string displayName)
        {
            string who = string.IsNullOrEmpty(displayName) ? "this module" : displayName;
            return "Your Allow for " + who + " was not recorded: the app's record of who is allowed could not be read or written just now. Try again?";
        }

        /// <summary>The question the Allow on a module's row asks before it records the grant (host 1.8.0).</summary>
        internal static string GrantPromptText(string displayName)
        {
            string name = string.IsNullOrEmpty(displayName) ? "This module" : displayName;
            return "Allow " + name + " to use the shared Claude Code sign-in?" + Environment.NewLine + Environment.NewLine
                   + SignInGrantSentence(name);
        }
    }
}
