#!/usr/bin/env python3
"""Measure the allow-list join: does knowing the rules kill the false alarms?

The stall detector cannot tell "blocked on a prompt" from "running a slow build".
The join adds a second, independent question about the same call -- would this
command have prompted AT ALL? -- answered from the permission rules already on
disk. This measures whether that question is worth asking.

Two things are measured, and the first matters more:

  RECALL   Of the calls a PERMISSION RULE blocked (toolDenialKind ==
           permission-rule -- see the ground-truth note below, the field has several
           values and reading the wrong one inverted this measurement once), how
           many does the matcher call something the module would RAISE on ("would
           prompt" or "would deny")? Anything else -- "would allow", or a call the
           rules cannot address -- is a PROVEN MISS: the detector would stay silent
           while the agent sat there. Misses are the failure mode that reads as "the
           feature doesn't work", so a matcher that trades recall for precision is
           worse than no matcher.

  FILTERING Of the slow completions that currently produce false alarms, how many
           would the join suppress?

Command text is read to evaluate it and is NEVER printed. Output is counts plus
executable ROOTS (program names), nothing else.

    python agentflow_join.py [--files N] [--threshold SECONDS]
"""

import argparse
import collections
import datetime as dt
import functools
import glob
import io
import json
import os
import re
import sys
import urllib.parse

HOME = os.path.expanduser("~")
USER_SETTINGS = os.path.join(HOME, ".claude", "settings.json")
MANAGED_SETTINGS = os.path.join(HOME, ".claude", "remote-settings.json")
# The third home tier the module reads (RuleLoader.cs) and this harness did not (RA-009): where a
# "for all projects (just you)" answer lands.
USER_LOCAL_SETTINGS = os.path.join(HOME, ".claude", "settings.local.json")
CLAUDE_GLOB = os.path.join(HOME, ".claude", "projects", "*", "*.jsonl")

WOULD_PROMPT = "would-prompt"
WOULD_ALLOW = "would-allow"
WOULD_DENY = "would-deny"
UNDECIDABLE = "undecidable"

# =====================================================================================
# GROUND TRUTH. Corrected 2026-09-17, and the correction matters more than the numbers.
#
# This harness originally treated `toolDenialKind == "user-rejected"` as "a prompt
# happened", and measured the rule matcher's recall against it. That is the wrong field
# value. Over the 120 most recent transcripts on 2026-09-17 the field carried these:
#
#   permission-rule   30   blocked BY A PERMISSION RULE  <- the rule matcher's truth
#   automode-blocked  25   blocked by the auto-mode model-side classifier
#   user-rejected     16   the human declined, rule-driven or not
#   interrupted        3   not a prompt
#   cancelled          1   not a prompt
#
# and by 2026-09-29 a sixth had appeared (automode-unavailable, 2: the auto-mode classifier
# model timed out, so the call was refused with no prompt and no rule involved). The counts
# above are a snapshot, not a contract: the BY DENIAL KIND table prints every kind it sees,
# and a kind not named in the constants below is printed as UNCLASSIFIED rather than under
# a label that reads as a classification (F020). Do not fold a new kind into
# DENIAL_NOT_A_PROMPT to make the table tidy; that hides the next one.
#
# Using `user-rejected` was wrong in both directions. It ignored `permission-rule`, the
# one class the matcher is supposed to predict and nearly twice as numerous, and it
# counted human refusals of calls the rules ALLOW -- which is why the misses clustered
# on `echo` and `cd`, commands the managed allow-list covers and a human declined
# anyway. No rule matcher can predict a person changing their mind.
#
# `automode-blocked` existing as its own label is the bigger find: the transcript states
# outright which denials came from the auto-mode classifier rather than the rules. The
# 0.09%-precision-in-auto finding was inferred from rule evaluation; this measures it.
# =====================================================================================

DENIAL_BY_RULE = "permission-rule"        # the rule matcher is accountable for these
DENIAL_BY_AUTOMODE = "automode-blocked"   # a model-side gate; rules cannot predict it
DENIAL_BY_AUTOMODE_UNAVAILABLE = "automode-unavailable"   # that gate's OUTAGE; no prompt either
DENIAL_BY_HUMAN = "user-rejected"         # may or may not have been rule-driven
DENIAL_NOT_A_PROMPT = ("interrupted", "cancelled")


def fires(verdict):
    """True when the shipped module would RAISE on this verdict.

    BlockedDetector.Decide fires on WouldPrompt and WouldDeny only: WouldAllow is "stalled but
    allowed" and Undecidable is "not decidable", and neither is ever raised. Every recall, miss,
    suppression and "still fires" count in this file goes through this one function, so the
    harness cannot again count a verdict the module never acts on as a catch. It did: an
    argument-less call scored would-prompt here and Undecidable in the module, and three of the
    thirty recall positives were of that shape (F018).
    """
    return verdict in (WOULD_PROMPT, WOULD_DENY)

# A leading VAR=value prefix is stripped before matching, per the same guidance.
_ENV_PREFIX = re.compile(r"^(?:[A-Za-z_][A-Za-z0-9_]*=\S*\s+)+")
# A segment that is nothing but an assignment: no program to name.
_ASSIGNMENT = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*=")
# Aligned with the C# RuleShape and the JS original (a tool name may carry digits; the inner text may
# span lines), the three-copies rule at matches() applied to the parser too (RA-010); no rule on this
# box exercised the difference.
_RULE = re.compile(r"^([A-Za-z_][A-Za-z0-9_]*)\(([\s\S]*)\)$")

# Every rule loaded without parentheses (`Edit`, `Bash`, `WebSearch`), by tool name, so main() can say
# how many there were. Claude Code and this harness match such a rule against every use of the tool; the
# shipped PermissionRules.cs compiled it as an anchored literal that never matched `Tool(arg)` until
# 2026-09-30 (RA-011), when it gained the same semantics, so the two compute the same verdicts where such
# rules exist and a recall figure from either describes the module.
BARE_RULES = []


def _note_bare_rule(entry):
    BARE_RULES.append(entry)


# =====================================================================================
# Compound-command splitting.
#
# Claude Code evaluates each sub-command of a compound separately -- that is the entire
# premise of permission-wildcarding's shell-style guidance -- so a chain is only
# "allowed" if EVERY part is. Getting the split wrong therefore corrupts the join in
# both directions: an over-split invents a root that was never a command, and an
# under-split hides a part that would have prompted.
#
# This WAS `re.split(r"\s*(?:&&|\|\||[;|])\s*")`, which is wrong in at least four ways
# that appear in real transcripts. It ignored a bare `&`, split on a `;` or `|` inside
# quotes, split inside a heredoc body (which is data, not commands), and split inside a
# `$(...)` substitution. Measured consequence, recorded in this directory's README: the
# misses clustered on roots `echo`, `cd` and `&`, and that accounted for most of the
# recall failure -- the failure mode the module cannot afford, because a miss means the
# companion stays silent while the agent sits blocked.
#
# Ported from the correct implementation in the sibling ai-acolyte project (named
# permission-wildcarding until 2026-09-25; `src/auto-learn.js`: splitSegmentsDetailed,
# normalizeShell, maskHeredocBodies, isCommentStart, isBashAmpersandSeparator) rather than
# rewritten, because that one is already exercised against both agents' full history there.
# `--difftest` checks this port against that original by running it under node, so the two
# cannot drift silently -- provided someone runs it: it exited DEGRADED for four days after
# the rename because the path was hard-coded, and nothing in the gate or the release
# checklist ran it (F019). js_original_candidates() below tries AGENTFLOW_JS_ORIGINAL first,
# then both sibling names beside every ancestor of the repository root, and the release
# checklist carries a row for the difftest since 2026-09-30.
# =====================================================================================

_PS_SHELL = re.compile(r"^(?:powershell|pwsh|ps)$")
_POSIX_SHELL = re.compile(r"^(?:bash|sh|zsh|fish|ksh|dash)$")

# An unquoted heredoc delimiter must be upper-case -- the real-world convention -- so
# `echo "a << b"` and the `<<<` here-string keep their ordinary handling.
_HEREDOC_OPENER = re.compile(
    r"(?<!<)<<-?[ \t]*(?:(['\"])([A-Za-z_][A-Za-z0-9_]*)\1|([A-Z][A-Z0-9_]*))")


def normalize_shell(shell, tool=None):
    """'powershell' or 'bash'. Mirrors normalizeShell(shell, tool)."""
    explicit = str(shell or "").strip().lower()
    tool_name = str(tool or "").strip().lower()
    if _PS_SHELL.match(explicit):
        return "powershell"
    if _POSIX_SHELL.match(explicit):
        return "bash"
    if explicit:
        return explicit
    if "powershell" in tool_name or tool_name == "pwsh":
        return "powershell"
    if tool_name == "bash":
        return "bash"
    if ("shell_command" in tool_name or "exec_command" in tool_name
            or tool_name == "shell"):
        return "powershell" if sys.platform == "win32" else "bash"
    return "bash"


def mask_heredoc_bodies(text):
    """Blank out heredoc bodies, keeping line count, so they cannot be segmented.

    A heredoc body is data, not commands, and it can sit inside quotes or a command
    substitution (`git commit -m "$(cat <<'EOF' ... EOF)"`), so masking it up front is
    simpler and safer than carrying it as parser state.
    """
    if "<<" not in text:
        return text
    output, pending = [], []
    for line in text.split("\n"):
        if pending:
            output.append("")
            if line.rstrip("\r").strip() == pending[0]:
                pending.pop(0)
            continue
        output.append(line)
        for match in _HEREDOC_OPENER.finditer(line):
            pending.append(match.group(2) or match.group(3))
    return "\n".join(output)


def _at(text, index):
    """text[index], or '' past either end. JS returns undefined; Python would wrap."""
    if index < 0 or index >= len(text):
        return ""
    return text[index]


def _is_comment_start(text, index):
    return text[index] == "#" and (index == 0 or _at(text, index - 1).isspace())


def _is_bash_ampersand_separator(text, index):
    """A bare `&` backgrounds a job; `&>` and `2>&1` are redirections, not separators."""
    if _at(text, index + 1) == ">":
        return False
    previous = index - 1
    while previous >= 0 and text[previous].isspace():
        previous -= 1
    return _at(text, previous) != ">"


def split_segments_detailed(command, shell=None):
    """[(value, separator)] for top-level separators only.

    Quoted and grouped constructs stay intact, so a caller can reject them rather than
    inventing a malformed root. `separator` is the one that PRECEDED the segment, and is
    None for the first.
    """
    mode = normalize_shell(shell)
    raw = "" if command is None else str(command)
    text = raw if mode == "powershell" else mask_heredoc_bodies(raw)

    segments = []
    current, quote, depth, separator = [], None, 0, None

    def flush():
        value = "".join(current).strip()
        del current[:]
        if value:
            segments.append((value, separator))

    i, n = 0, len(text)
    while i < n:
        ch = text[i]
        nxt = _at(text, i + 1)

        if quote == "single":
            current.append(ch)
            if mode == "powershell" and ch == "'" and nxt == "'":
                i += 1
                current.append(text[i])
            elif ch == "'":
                quote = None
            i += 1
            continue

        if quote == "double":
            current.append(ch)
            if (mode == "powershell" and ch == "`") or (mode != "powershell" and ch == "\\"):
                if i + 1 < n:
                    i += 1
                    current.append(text[i])
            elif ch == '"':
                quote = None
            i += 1
            continue

        # PowerShell block comment <# ... #>
        if mode == "powershell" and ch == "<" and nxt == "#":
            end = text.find("#>", i + 2)
            current.append(" ")
            i = (n if end == -1 else end + 1) + 1
            continue

        # PowerShell here-string @" ... "@ / @' ... '@
        if mode == "powershell" and ch == "@" and (nxt == '"' or nxt == "'"):
            terminator = '"@' if nxt == '"' else "'@"
            end = text.find(terminator, i + 2)
            current.append(" ")
            i = n if end == -1 else end + len(terminator)
            continue

        if _is_comment_start(text, i):
            while i < n and text[i] != "\n" and text[i] != "\r":
                i += 1
            flush()
            separator = "\n"
            if _at(text, i) == "\r" and _at(text, i + 1) == "\n":
                i += 1
            i += 1
            continue

        if ch == "'":
            quote = "single"
            current.append(ch)
            i += 1
            continue
        if ch == '"':
            quote = "double"
            current.append(ch)
            i += 1
            continue
        if (mode == "powershell" and ch == "`") or (mode != "powershell" and ch == "\\"):
            current.append(ch)
            if i + 1 < n:
                i += 1
                current.append(text[i])
            i += 1
            continue

        if ch in "([{":
            depth += 1
            current.append(ch)
            i += 1
            continue
        if ch in ")]}":
            depth = max(0, depth - 1)
            current.append(ch)
            i += 1
            continue

        if depth == 0:
            length = 0
            if ch == "\r" or ch == "\n" or ch == ";":
                length = 2 if (ch == "\r" and nxt == "\n") else 1
            elif ch == "&" and nxt == "&":
                length = 2
            elif ch == "|" and (nxt == "|" or nxt == "&"):
                length = 2
            elif ch == "|":
                length = 1
            elif (mode != "powershell" and ch == "&"
                  and _is_bash_ampersand_separator(text, i)):
                length = 1
            if length:
                flush()
                separator = "\n" if ch in "\r\n" else text[i:i + length]
                i += length
                continue

        current.append(ch)
        i += 1

    flush()
    return segments


def split_command_segments(command, shell=None):
    """Just the segment texts, which is all the join needs."""
    return [value for value, _separator in split_segments_detailed(command, shell)]


def load_rules():
    """Merged (deny, ask, allow) as {tool: [patterns]}, the three HOME tiers the module reads.

    Arrays MERGE across tiers rather than the managed one replacing the user's,
    and evaluation is deny -> ask -> allow. That ordering is why a managed `ask`
    beats a user `allow`: the ask matches first and never reaches the allow.

    settings.json, remote-settings.json and settings.local.json, the set RuleLoader.cs reads
    (RA-009); the two PROJECT-scope files are merged per call in walk(), because they depend
    on the session's cwd.
    """
    buckets = {k: collections.defaultdict(list) for k in ("deny", "ask", "allow")}
    sources = 0
    for path in (USER_SETTINGS, MANAGED_SETTINGS, USER_LOCAL_SETTINGS):
        try:
            with open(path, "r", encoding="utf-8-sig") as handle:
                data = json.load(handle)
        except (OSError, ValueError):
            continue
        sources += 1
        perms = data.get("permissions") or {}
        for key in buckets:
            for entry in perms.get(key) or []:
                match = _RULE.match(entry.strip())
                if match:
                    buckets[key][match.group(1)].append(match.group(2))
                else:
                    buckets[key][entry.strip()].append("*")
                    _note_bare_rule(entry.strip())
    return buckets, sources


def project_paths(cwd):
    """The two project-scope files Claude Code reads for a session started in `cwd`, RuleLoader.ProjectPaths."""
    if not isinstance(cwd, str) or not cwd.strip() or not os.path.isabs(cwd):
        return []
    return [os.path.join(cwd, ".claude", "settings.json"),
            os.path.join(cwd, ".claude", "settings.local.json")]


# (id(home buckets), cwd) -> merged buckets; the files that contributed at least one rule.
_PROJECT_BUCKETS = {}
PROJECT_FILES_WITH_RULES = set()


def buckets_for(cwd, home):
    """`home` plus the project-scope rules for `cwd`, merged the way the module merges them.

    The module evaluates a call against three home tiers PLUS the two project files under the
    session's cwd (RuleLoader.WithProjectRules); this harness evaluated two home tiers, so the first
    "for this project (just you)" grant would have made it score a call the module leaves alone as
    would-prompt (RA-009). Arrays concatenate across tiers, evaluation stays deny -> ask -> allow.
    Returns `home` itself when the cwd contributes nothing, so the common case allocates nothing.
    """
    key = (id(home), (cwd or "").lower())
    if key in _PROJECT_BUCKETS:
        return _PROJECT_BUCKETS[key]
    merged = home
    for path in project_paths(cwd):
        tier, count = load_one_tier(path)
        if not count:
            continue
        if merged is home:
            merged = {k: collections.defaultdict(list, {t: list(p) for t, p in home[k].items()}) for k in home}
        for k in tier:
            for tool, patterns in tier[k].items():
                merged[k][tool].extend(patterns)
        PROJECT_FILES_WITH_RULES.add(path)
    _PROJECT_BUCKETS[key] = merged
    return merged


_COMMAND_TOOLS = ("Bash", "PowerShell")


def load_one_tier(path):
    """(deny, ask, allow) for a SINGLE settings file, unmerged.

    load_rules() merges the tiers because that is what the agent evaluates. This does not,
    because the question below is about one tier specifically: a rule in the MANAGED file is
    one the user's own `allow` cannot reach and auto-accept cannot override.
    """
    buckets = {k: collections.defaultdict(list) for k in ("deny", "ask", "allow")}
    try:
        with open(path, "r", encoding="utf-8-sig") as handle:
            data = json.load(handle)
    except (OSError, ValueError):
        return buckets, 0
    count = 0
    perms = data.get("permissions") or {}
    for key in buckets:
        for entry in perms.get(key) or []:
            entry = entry.strip()
            match = _RULE.match(entry)
            if match:
                buckets[key][match.group(1)].append(match.group(2))
            else:
                buckets[key][entry].append("*")
                _note_bare_rule(entry)
            count += 1
    return buckets, count


def addressable_parts(tool, tool_input):
    """The strings a rule can match against, mirroring classify_call's decomposition."""
    if tool in _COMMAND_TOOLS:
        command = (tool_input or {}).get("command")
        if not isinstance(command, str) or not command.strip():
            return []
        parts = split_command_segments(
            command, "powershell" if tool == "PowerShell" else "bash")
        out = []
        for part in parts:
            part = _ENV_PREFIX.sub("", part).strip()
            if part:
                out.append(part)
        return out
    for key in ("file_path", "path", "notebook_path", "url", "pattern"):
        value = (tool_input or {}).get(key)
        if isinstance(value, str) and value:
            return [value]
    # Nothing a rule can address: NO parts, so no tier can claim it. This returned [""], which let a
    # bare tool-name rule "match" an argument-less call the shipped EvaluateCall never consults a
    # rule for (F018).
    return []


def blocked_by_one_tier(tool, tool_input, tier):
    """True when an ask or deny pattern IN THAT TIER matches any addressable part.

    Allow is ignored on purpose: an allow in the managed file is not a reason to expect a
    prompt, and a managed `ask` is not cancelled by a user `allow` (deny -> ask -> allow).
    """
    for part in addressable_parts(tool, tool_input):
        for key in ("deny", "ask"):
            for pattern in tier[key].get(tool, ()):
                if matches(tool, pattern, part):
                    return True
    return False


def tier_report(files, buckets):
    """Does the auto-mode stand-down throw away prompts a MANAGED rule guarantees?

    The stand-down is an allow-list of exactly `default`, on a measured ~0.4% precision
    everywhere else. The objection worth testing: a managed `ask` beats auto-accept, so a curl
    call blocks in auto mode as well, and standing down there discards a CERTAINTY rather than a
    prediction.

    Two predictors over the same corpus and the same ground truth
    (`toolDenialKind == "permission-rule"`):

      WIDE    what the module ships: any WouldPrompt or WouldDeny from the merged rules
      MANAGED only a call an ask/deny rule in remote-settings.json matches
    """
    managed, managed_rules = load_one_tier(MANAGED_SETTINGS)
    _user, user_rules = load_one_tier(USER_SETTINGS)
    print("rules: %d user, %d managed" % (user_rules, managed_rules))
    managed_tools = sorted(set(list(managed["ask"]) + list(managed["deny"])))
    print("managed ask/deny tools: %s" % (", ".join(managed_tools) or "(none)"))
    print("transcripts: %d\n" % len(files))

    stats = collections.defaultdict(collections.Counter)
    hits = collections.defaultdict(list)
    for path in files:
        for tool, _wait, denial, result, root, mode, tool_input, _cwd in walk(path, buckets):
            counter = stats[mode or "unknown"]
            counter["calls"] += 1
            truth = denial == DENIAL_BY_RULE
            wide = fires(result)
            narrow = blocked_by_one_tier(tool, tool_input, managed)
            if truth:
                counter["real"] += 1
            if wide:
                counter["wide"] += 1
                counter["wide_hit"] += 1 if truth else 0
            if narrow:
                counter["narrow"] += 1
                if truth:
                    counter["narrow_hit"] += 1
                    # The ROOT walk() already yields, never the input. This appended the first 64
                    # characters of str(tool_input) -- command text for Bash, a path for Read -- and
                    # printed them, against the rule at the top of this file and in the README that
                    # command text is read and never printed (F016). privacy_selftest pins it.
                    if len(hits[mode]) < 4:
                        hits[mode].append((tool, root or tool))

    print("%-12s %8s %5s %9s %8s %8s %8s %8s"
          % ("mode", "calls", "real", "wide", "wide P", "managed", "mgd P", "mgd R"))
    for mode in sorted(stats, key=lambda m: -stats[m]["calls"]):
        c = stats[mode]
        wp = (100.0 * c["wide_hit"] / c["wide"]) if c["wide"] else 0.0
        mp = (100.0 * c["narrow_hit"] / c["narrow"]) if c["narrow"] else 0.0
        mr = (100.0 * c["narrow_hit"] / c["real"]) if c["real"] else 0.0
        print("%-12s %8d %5d %9d %7.2f%% %8d %7.1f%% %7.0f%%"
              % (mode, c["calls"], c["real"], c["wide"], wp, c["narrow"], mp, mr))
    print()
    for mode in sorted(hits):
        for tool, root in hits[mode]:
            print("  %-11s managed rule caught a real block: %-8s root=%s" % (mode, tool, root))


@functools.lru_cache(maxsize=8192)
def _compiled(pattern):
    """`*` is the only wildcard; every other metacharacter is a literal. A `*` spans a line break (re.DOTALL), as the
    shipping C# matcher's has since N-audit-1106-112: without it a mid-rule wildcard stopped at the first newline of a
    multi-line command part (a heredoc commit), and the two copies disagreed (N-bd-w5-agentflow-1-01). The prefix path
    below already agreed, because it uses startswith."""
    return re.compile("^" + re.escape(pattern).replace("\\*", ".*") + "$", re.DOTALL)


def matches(tool, pattern, value):
    """One rule pattern against one concrete value, with Claude Code's two documented
    command-specifier rules.

    Both were missing and both bite on this box's real settings (702 rules, user +
    managed), which is why they are spelled out here rather than left to a reader:

      1. `Tool(cmd:*)` is an equivalent spelling of `Tool(cmd *)`. **86 rules use the
         colon form.** Without this normalization they fall through to a prefix test
         against the literal text `cmd:`, which matches no real command at all -- so 86
         allow rules were silently inert and this harness over-reported would-prompt.
      2. A trailing `*` preceded by a space also matches the BARE command, so
         `Bash(ls *)` matches `ls`. That holds only while the trailing `*` is the rule's
         ONLY wildcard; a rule with a second `*` does not get the allowance. One rule
         here is in that second category, few enough to be missed by inspection.

    Kept deliberately parallel to modules/AgentFlow/PermissionRules.cs, which is the
    shipping copy, and to ai-acolyte/src/permission-match.js (permission-wildcarding until
    2026-09-25), which is the original. Three copies of one matcher drift; changing one means
    changing all three.

      3. `WebFetch(domain:<host>)` is matched against the HOSTNAME of the requested URL,
         not the URL text (Claude Code's documented specifier). Compiling `domain:x` as an
         anchored literal against the URL matched nothing, so every WebFetch rule was inert
         and every WebFetch call read as would-prompt (F017). Added here on 2026-09-30, and
         to the C# copy the same day (RA-011), ported from domain_matches below so the two
         agree; main() still says when it loads one.

      4. A PAREN-LESS rule (`Edit`, `Bash`) is the whole tool: load_rules stores it as
         pattern `*` and `*` matches every value, which is Claude Code's documented meaning.
         The C# copy compiled such a rule to an anchored literal that matched no `Tool(arg)`
         until 2026-09-30 (RA-011); PermissionRules.cs matches the whole tool since, and item 3's
         `domain:` semantics landed there the same day, so the three copies agree on both.
    """
    if tool == "WebFetch" and pattern.startswith("domain:"):
        return domain_matches(pattern[len("domain:"):], value)
    if tool in _COMMAND_TOOLS and pattern.endswith(":*"):
        pattern = pattern[:-2] + " *"
    if pattern == "*" or pattern == "":
        return True
    if (tool in _COMMAND_TOOLS and pattern.count("*") == 1
            and pattern.endswith(" *")):
        head = pattern[:-2]
        return value == head or value.startswith(head + " ")
    return bool(_compiled(pattern).match(value))


def domain_matches(rule_domain, url):
    """Claude Code's `domain:` semantics for a WebFetch rule against one requested URL.

    Case-insensitive, one trailing '.' stripped from both sides; `*` alone matches every
    host; a leading `*.` matches any number of leading labels but NOT the bare domain; any
    other `*` matches only within a single label; no other wildcard form.
    """
    try:
        host = urllib.parse.urlparse(url).hostname or ""
    except ValueError:
        return False
    host = host.lower().rstrip(".")
    rule = (rule_domain or "").lower().rstrip(".")
    if not host or not rule:
        return False
    if rule == "*":
        return True
    if rule.startswith("*."):
        base = rule[2:]
        return host != base and host.endswith("." + base)
    if "*" in rule:
        return re.match("^" + re.escape(rule).replace("\\*", "[^.]*") + "$", host) is not None
    return host == rule


def verdict_for(tool, value, buckets):
    """deny -> ask -> allow -> nothing matched (which also prompts)."""
    for key, result in (("deny", WOULD_DENY), ("ask", WOULD_PROMPT),
                        ("allow", WOULD_ALLOW)):
        for pattern in buckets[key].get(tool, ()):
            if matches(tool, pattern, value):
                return result
    return WOULD_PROMPT


def program_name(parts):
    """The ROOT this harness prints for a command: a bare program name, never a path.

    The first whitespace token of the first segment, quotes and all, was the root, and `missed roots`
    and the --tiers hit lines printed it: a command that starts with a quoted absolute executable (the
    shape this box's own toolbox instructions prescribe for its Python) or an assignment whose value is
    a path put the account name and the project layout on stdout, against the no-paths rule at the top
    of this file, and privacy_selftest's positive was `curl`, which cannot see it (RA-012; 2.5% of the
    roots on this box). Reduced where it is derived: the VAR=value prefix stripped as before, a segment
    that is only an assignment skipped, surrounding quotes removed, the last path segment taken on
    either separator, and a token that still carries a drive or a separator printed as `path`.
    """
    saw_anything = False
    for part in parts:
        stripped = _ENV_PREFIX.sub("", part).strip()
        if not stripped:
            continue
        saw_anything = True
        token = stripped.split()[0]
        if _ASSIGNMENT.match(token):
            continue
        token = token.strip("\"'")
        token = token.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1]
        if not token or ":" in token or "/" in token:
            return "path"
        return token
    return "assignment" if saw_anything else "?"


def classify_call(tool, tool_input, buckets):
    """Verdict for a whole tool call, most restrictive part wins."""
    if tool in ("Bash", "PowerShell"):
        command = (tool_input or {}).get("command")
        if not isinstance(command, str) or not command.strip():
            return UNDECIDABLE, None
        # The tool name is what says which shell's quoting rules apply, and it changes
        # the answer: a backtick escapes in PowerShell and a backslash does in bash.
        parts = split_command_segments(command, "powershell" if tool == "PowerShell"
                                       else "bash")
        if not parts:
            return UNDECIDABLE, None
        root = program_name(parts)
        seen = set()
        for part in parts:
            part = _ENV_PREFIX.sub("", part).strip()
            if not part:
                continue
            seen.add(verdict_for(tool, part, buckets))
        for result in (WOULD_DENY, WOULD_PROMPT, WOULD_ALLOW):
            if result in seen:
                return result, root
        return UNDECIDABLE, root

    for key in ("file_path", "path", "notebook_path", "url", "pattern"):
        value = (tool_input or {}).get(key)
        if isinstance(value, str) and value:
            return verdict_for(tool, value, buckets), tool
    # No addressable argument: UNDECIDABLE, mirroring PermissionRules.EvaluateCall (which returns
    # Undecidable before any rule is consulted) and the C# WITNESS "a call the rules cannot address
    # is NOT reported as blocked". This used to evaluate the bare tool name, whose fall-through is
    # would-prompt -- a verdict that could not come out any other way and so was not evidence --
    # or would-allow when a bare tool-name allow rule existed. 3.3% of calls, 12% of the wouldPrompt
    # verdicts and 3 of the 30 recall positives were of that shape, so the README's recall figure
    # described this harness's predictor rather than the module's (F018). matcher_selftest pins it.
    return UNDECIDABLE, tool


def parse_ts(value):
    if not isinstance(value, str):
        return None
    try:
        return dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None


def walk(path, buckets):
    """[(tool, wait_seconds, denial, verdict, root, permission_mode, tool_input, cwd)] per transcript.

    `cwd` rides on the records the way permissionMode does and is carried forward in file order; the
    call is classified against `buckets` plus the project-scope rule files under the cwd it started
    in (buckets_for, RA-009), which is where Claude Code resolves them too.

    The permission mode is CARRIED FORWARD positionally, by file order, and that is not
    a shortcut. Measured 2026-09-17 over the 60 most recent transcripts:

      * `permissionMode` rides on `type:"user"` records -- 702 of them -- and never on
        a tool call, so a call's mode has to come from the last user turn before it.
      * a runtime flip emits its own `type:"permission-mode"` record whose ONLY keys
        are `permissionMode`, `sessionId` and `type`. It carries **no timestamp**, so
        anything that sorts records by time drops every mode change on the floor. File
        order is the only ordering that works.
      * distribution across that sample: auto 671, acceptEdits 26, default 6, plan 3.

    This harness did not read the field at all until now, which meant the mode split in
    this directory's README -- the measurement the whole "AgentFlow is a default-mode
    feature" conclusion rests on -- was attributed by hand and not reproducible from
    committed code. That is the gap this closes.

    The mode is attributed at the moment the call STARTS, not when its result arrives,
    because that is when the permission decision was taken.
    """
    starts, out = {}, []
    mode = None
    cwd = None
    try:
        handle = open(path, "r", encoding="utf-8", errors="replace")
    except OSError:
        return out
    with handle:
        for line in handle:
            line = line.strip()
            if not line:
                continue
            try:
                record = json.loads(line)
            except ValueError:
                continue

            # BEFORE the content check below, because a `permission-mode` record has no
            # message and no content, so reading the mode afterwards would never see one.
            declared = record.get("permissionMode")
            if isinstance(declared, str) and declared:
                mode = declared
            declared_cwd = record.get("cwd")
            if isinstance(declared_cwd, str) and declared_cwd:
                cwd = declared_cwd

            when = parse_ts(record.get("timestamp"))
            denial = record.get("toolDenialKind")
            content = record.get("message", {}).get("content")
            if not isinstance(content, list):
                continue
            for block in content:
                if not isinstance(block, dict):
                    continue
                if block.get("type") == "tool_use":
                    starts[block.get("id")] = (when, block.get("name") or "?",
                                               block.get("input"), mode, cwd)
                elif block.get("type") == "tool_result":
                    started = starts.pop(block.get("tool_use_id"), None)
                    if not started or started[0] is None or when is None:
                        continue
                    wait = (when - started[0]).total_seconds()
                    if wait < 0:
                        continue
                    result, root = classify_call(started[1], started[2],
                                                 buckets_for(started[4], buckets))
                    out.append((started[1], wait, denial, result, root,
                                started[3] or "unknown", started[2], started[4]))
    return out


# =====================================================================================
# Splitter verification.
#
# Every case below is one the OLD regex splitter got wrong, or one that guards a rule
# the port could plausibly drop. The ones marked WITNESS are the regressions: if the
# splitter is reverted to `re.split`, those are the assertions that fail, so a passing
# suite with them present means something.
# =====================================================================================

SPLITTER_CASES = (
    # (label, command, shell, expected segments)
    ("WITNESS a bare & backgrounds a job and IS a separator",
     "sleep 1 & echo done", "bash", ["sleep 1", "echo done"]),
    ("WITNESS 2>&1 is a redirection, NOT a separator",
     "make 2>&1 | tee log", "bash", ["make 2>&1", "tee log"]),
    ("&> is a redirection, not a separator",
     "cmd &> out.txt", "bash", ["cmd &> out.txt"]),
    ("WITNESS a ; inside single quotes does not split",
     "echo 'a;b'", "bash", ["echo 'a;b'"]),
    ("WITNESS a | inside double quotes does not split",
     'grep "a|b" file', "bash", ['grep "a|b" file']),
    ("WITNESS a heredoc body is data and is never segmented",
     "cat <<'EOF'\na; b && c\nEOF", "bash", ["cat <<'EOF'"]),
    ("WITNESS a $(...) substitution is not segmented",
     "echo $(date; ls)", "bash", ["echo $(date; ls)"]),
    ("a backslash escapes the next character in bash",
     "echo a\\;b", "bash", ["echo a\\;b"]),
    ("&& splits", "a && b", "bash", ["a", "b"]),
    ("|| splits", "a || b", "bash", ["a", "b"]),
    ("|& splits", "a |& b", "bash", ["a", "b"]),
    ("a newline splits", "a\nb", "bash", ["a", "b"]),
    ("CRLF is ONE separator, not two",
     "a\r\nb", "bash", ["a", "b"]),
    ("a comment runs to end of line and its contents never split",
     "ls # a; b && c", "bash", ["ls"]),
    ("a # mid-token is not a comment",
     "git show HEAD#1", "bash", ["git show HEAD#1"]),
    ("WITNESS a PowerShell here-string is opaque",
     "Set-Content f @'\na; b\n'@", "powershell", ["Set-Content f"]),
    # The comment collapses to a single space and the text either side keeps its own,
    # so three spaces is correct rather than sloppy. Verified against the JS original,
    # which produces the same string; the hand-written expectation here was wrong first.
    ("a PowerShell block comment is opaque",
     "ls <# a; b #> -Force", "powershell", ["ls   -Force"]),
    ("a backtick escapes in PowerShell, a backslash does not",
     "echo a`;b", "powershell", ["echo a`;b"]),
    ("a Windows path's backslashes survive PowerShell splitting",
     r"Get-Item C:\temp\x; ls", "powershell", [r"Get-Item C:\temp\x", "ls"]),
    ("a doubled single quote inside a PowerShell literal does not end it",
     "echo 'it''s; fine'", "powershell", ["echo 'it''s; fine'"]),
    ("nested braces keep a block intact",
     "foreach ($x in $y) { a; b }", "powershell",
     ["foreach ($x in $y) { a; b }"]),
    ("empty input yields no segments", "", "bash", []),
    ("whitespace only yields no segments", "   \n  ", "bash", []),
    ("None is not a crash", None, "bash", []),
)


def splitter_selftest():
    failures = 0
    print("splitter self-test")
    for label, command, shell, expected in SPLITTER_CASES:
        got = split_command_segments(command, shell)
        if got == expected:
            print("  PASS %s" % label)
        else:
            failures += 1
            print("  FAIL %s" % label)
            print("       want %r" % (expected,))
            print("       got  %r" % (got,))
    print("\n%d/%d passed" % (len(SPLITTER_CASES) - failures, len(SPLITTER_CASES)))
    return 1 if failures else 0


def _buckets_from(deny=(), ask=(), allow=()):
    buckets = {k: collections.defaultdict(list) for k in ("deny", "ask", "allow")}
    for key, entries in (("deny", deny), ("ask", ask), ("allow", allow)):
        for entry in entries:
            match = _RULE.match(entry.strip())
            if match:
                buckets[key][match.group(1)].append(match.group(2))
            else:
                buckets[key][entry.strip()].append("*")
    return buckets


def matcher_selftest():
    """The matcher properties the shipped module pins on its side, pinned here too.

    WITNESS-marked cases are the regressions: revert classify_call's undecidable tail or the
    domain matcher and those are the assertions that fail.
    """
    failures = 0
    print("\nmatcher self-test")
    allow_read = _buckets_from(allow=("Read(*)", "WebSearch"))
    domain_allow = _buckets_from(allow=("WebFetch(domain:example.com)", "WebFetch(domain:*.docs.test)"))

    def check(label, condition):
        nonlocal failures
        if condition:
            print("  PASS %s" % label)
        else:
            failures += 1
            print("  FAIL %s" % label)

    # F018: mirrors AgentFlowModule.cs's WITNESS "a call the rules cannot address is NOT reported as blocked".
    check("WITNESS an argument-less Agent call is UNDECIDABLE, not would-prompt",
          classify_call("Agent", {"prompt": "x", "description": "y"}, allow_read) == (UNDECIDABLE, "Agent"))
    check("WITNESS a bare tool-name allow rule does not reach an argument-less call (WebSearch)",
          classify_call("WebSearch", {"query": "x"}, allow_read) == (UNDECIDABLE, "WebSearch"))
    check("an addressable call is still evaluated (Read with a file_path is would-allow)",
          classify_call("Read", {"file_path": "C:/x.txt"}, allow_read) == (WOULD_ALLOW, "Read"))
    check("addressable_parts of an argument-less call is empty, so no tier can claim it",
          addressable_parts("Agent", {"prompt": "x"}) == [])
    check("undecidable does not fire; would-prompt and would-deny do",
          not fires(UNDECIDABLE) and not fires(WOULD_ALLOW) and fires(WOULD_PROMPT) and fires(WOULD_DENY))

    # F017: WebFetch(domain:...) against the hostname, per the documented semantics.
    check("WITNESS domain:example.com matches https://example.com/path",
          matches("WebFetch", "domain:example.com", "https://example.com/path"))
    check("domain:example.com does not match a subdomain",
          not matches("WebFetch", "domain:example.com", "https://sub.example.com/"))
    check("domain:*.docs.test matches a subdomain at any depth",
          matches("WebFetch", "domain:*.docs.test", "https://a.b.docs.test/x"))
    check("domain:*.docs.test does not match the bare domain",
          not matches("WebFetch", "domain:*.docs.test", "https://docs.test/"))
    check("domain:* matches every host", matches("WebFetch", "domain:*", "https://anything.example/"))
    check("a mid-label * stays within one label",
          matches("WebFetch", "domain:ex*.com", "https://example.com") and
          not matches("WebFetch", "domain:ex*.com", "https://ex.ample.com"))
    check("case and a trailing dot are ignored",
          matches("WebFetch", "domain:Example.COM.", "https://EXAMPLE.com./x"))
    check("a WebFetch call to an allowed domain is would-allow through classify_call",
          classify_call("WebFetch", {"url": "https://example.com/a"}, domain_allow) == (WOULD_ALLOW, "WebFetch"))
    check("a WebFetch call to another host still would-prompt",
          classify_call("WebFetch", {"url": "https://other.test/a"}, domain_allow) == (WOULD_PROMPT, "WebFetch"))
    check("a URL that does not parse is not matched",
          not matches("WebFetch", "domain:example.com", "http://[::1"))

    # RA-011: a paren-less rule is the whole tool, Claude Code's documented semantics. The C# copy was
    # behind until 2026-09-30 (it compiled `Edit` to a literal that matches no `Edit(path)`); it matches
    # the whole tool since, and SelfCheckRules pins the same two cases there. main() still says when
    # such a rule is loaded.
    bare_allow = _buckets_from(allow=("Edit",))
    bare_deny = _buckets_from(deny=("Bash",))
    check("WITNESS a paren-less allow rule covers every use of the tool (Edit is would-allow)",
          classify_call("Edit", {"file_path": "C:/x.txt"}, bare_allow) == (WOULD_ALLOW, "Edit"))
    check("a paren-less deny rule denies every command of the tool",
          classify_call("Bash", {"command": "ls -la"}, bare_deny) == (WOULD_DENY, "ls"))
    # N-bd-w5-agentflow-1-01: a mid-rule `*` spans a line break, as the shipping C# matcher's does (N-audit-1106-112).
    check("WITNESS a mid-rule wildcard spans a line break in a multi-line command part",
          matches("Bash", "git commit -m * --no-edit", "git commit -m \"subject\n\nbody\" --no-edit") and
          not matches("Bash", "git commit -m * --no-edit", "git commit -m \"subject\n\nbody\""))
    check("_RULE parses a tool name with digits and an argument spanning lines",
          _RULE.match("Tool2(a\nb)") is not None and _RULE.match("Tool2(a\nb)").group(1) == "Tool2")

    # RA-012: the printed root is a program name, never a path.
    check("WITNESS a quoted absolute executable prints as its program name",
          classify_call("Bash", {"command": "\"C:\\Users\\someone\\AppData\\Local\\python.exe\" run.py"},
                        bare_deny)[1] == "python.exe")
    check("a VAR=<path> prefix is stripped and the program follows",
          classify_call("Bash", {"command": "FOO=C:\\Users\\someone\\x bar --flag"}, bare_deny)[1] == "bar")
    check("an assignment-only first segment is skipped, and an assignment-only command prints as 'assignment'",
          classify_call("Bash", {"command": "FOO=C:\\Users\\someone\\x; ls"}, bare_deny)[1] == "ls" and
          classify_call("Bash", {"command": "FOO=C:\\Users\\someone\\x"}, bare_deny)[1] == "assignment")
    check("a bare Unix path prints as its program name",
          classify_call("Bash", {"command": "/usr/bin/env python3 x.py"}, bare_deny)[1] == "env")
    check("a drive letter with nothing after it prints as 'path'",
          classify_call("Bash", {"command": "D: && dir"}, bare_deny)[1] == "path")
    return 1 if failures else 0


def privacy_selftest():
    """tier_report over a synthetic transcript and a synthetic managed tier must print the ROOT of a
    caught call and never its command text (F016). The secret below is invented for this test."""
    import contextlib
    import tempfile

    global USER_SETTINGS, MANAGED_SETTINGS, USER_LOCAL_SETTINGS
    failures = 0
    print("\nprivacy self-test")
    secret = "SYNTHETIC-SECRET-TOKEN-0000"
    scratch = tempfile.mkdtemp(prefix="agentflow-join-privacy-")
    saved = (USER_SETTINGS, MANAGED_SETTINGS, USER_LOCAL_SETTINGS)
    try:
        USER_SETTINGS = os.path.join(scratch, "settings.json")
        MANAGED_SETTINGS = os.path.join(scratch, "remote-settings.json")
        # Pointed at a file that does not exist, so the box's real settings.local.json (RA-009 made
        # load_rules read it) cannot reach a test that scores synthetic rules.
        USER_LOCAL_SETTINGS = os.path.join(scratch, "settings.local.json")
        with open(USER_SETTINGS, "w", encoding="utf-8") as handle:
            json.dump({"permissions": {"allow": ["Bash(ls *)"]}}, handle)
        with open(MANAGED_SETTINGS, "w", encoding="utf-8") as handle:
            json.dump({"permissions": {"ask": ["Bash(curl *)", "Bash(*python.exe*)"]}}, handle)
        transcript = os.path.join(scratch, "session.jsonl")
        # THE TOKEN SITS RIGHT AFTER THE ROOT WORD (offset 5 in the command, 18 in str(tool_input)),
        # so any rendering that shows the command's second word carries it whole. It used to sit past
        # a 64-character prefix, so the `secret not in text` clause could not fail on the exact F016
        # regression (the old str(tool_input)[:64] dump held 20 of its 27 characters) and the suite
        # failed only through the `{'command'` clause (RA-013). Each clause below names the rendering
        # shape it kills.
        # A second, quoted-absolute-path command in the same transcript: the root printed for it must be
        # the program name and never the path (RA-012); the managed `*python.exe*` rule is what makes it
        # a --tiers hit line.
        path_command = ("\"C:\\Users\\synthetic-account\\AppData\\Local\\python.exe\" "
                        "D:\\projects\\secret-layout\\run.py")
        records = [
            {"type": "user", "permissionMode": "default", "timestamp": "2026-09-30T10:00:00Z",
             "message": {"content": "hello"}},
            {"timestamp": "2026-09-30T10:00:01Z", "message": {"content": [
                {"type": "tool_use", "id": "t1", "name": "Bash",
                 "input": {"command": "curl %s -H 'Authorization: Bearer x' https://x.test" % secret}}]}},
            {"timestamp": "2026-09-30T10:00:31Z", "toolDenialKind": DENIAL_BY_RULE,
             "message": {"content": [{"type": "tool_result", "tool_use_id": "t1"}]}},
            {"timestamp": "2026-09-30T10:01:01Z", "message": {"content": [
                {"type": "tool_use", "id": "t2", "name": "Bash", "input": {"command": path_command}}]}},
            {"timestamp": "2026-09-30T10:01:31Z", "toolDenialKind": DENIAL_BY_RULE,
             "message": {"content": [{"type": "tool_result", "tool_use_id": "t2"}]}},
        ]
        with open(transcript, "w", encoding="utf-8") as handle:
            for record in records:
                handle.write(json.dumps(record) + "\n")
        buckets, _sources = load_rules()
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            tier_report([transcript], buckets)
        text = out.getvalue()

        def check(label, condition):
            nonlocal failures
            if condition:
                print("  PASS %s" % label)
            else:
                failures += 1
                print("  FAIL %s" % label)

        check("WITNESS the managed rule's catch is reported, by root",
              "managed rule caught a real block: Bash     root=curl" in text)
        check("the token is never printed (kills any rendering that shows the command's second word)",
              secret not in text)
        check("the tool_input dict is never printed (kills str(tool_input) and every prefix of it)",
              "{'command'" not in text)
        check("no run of the command's own text is printed (kills tool_input['command'][:n] for n >= 9)",
              ("curl " + secret[:4]) not in text)
        check("no path or input dict leaks either", "file_path" not in text and "Authorization" not in text)
        check("WITNESS RA-012: the quoted absolute executable is reported by its program name",
              "managed rule caught a real block: Bash     root=python.exe" in text)
        check("RA-012: no account name, drive or separator from that command is printed",
              "synthetic-account" not in text and "secret-layout" not in text and "C:" not in text
              and "\\" not in text)
    finally:
        USER_SETTINGS, MANAGED_SETTINGS, USER_LOCAL_SETTINGS = saved
        for name in ("settings.json", "remote-settings.json", "session.jsonl"):
            try:
                os.remove(os.path.join(scratch, name))
            except OSError:
                pass
        try:
            os.rmdir(scratch)
        except OSError:
            pass
    return 1 if failures else 0


def difftest_plumbing_selftest():
    """Where --difftest looks for the JS original, and what it exits with when it cannot compare
    (N-fulltier-1107-02). A synthetic tree in the layout this workstation has: the main checkout and
    the sibling side by side in one folder, the worktree in another, so no ANCESTOR of the worktree
    holds the sibling and only the derived main checkout can find it."""
    import contextlib
    import shutil
    import tempfile

    failures = 0
    print("\ndifftest plumbing self-test")

    def check(label, ok):
        nonlocal failures
        if ok:
            print("  ok   %s" % label)
        else:
            failures += 1
            print("  FAIL %s" % label)

    scratch = tempfile.mkdtemp(prefix="agentflow-join-difftest-")
    try:
        main = os.path.join(scratch, "projects", "companion")
        pointer = os.path.join(main, ".git", "worktrees", "lane")
        worktree = os.path.join(scratch, "worktrees", "lane")
        sibling = os.path.join(scratch, "projects", "ai-acolyte", "src", "auto-learn.js")
        for folder in (pointer, worktree, os.path.dirname(sibling)):
            os.makedirs(folder)
        with open(os.path.join(pointer, "commondir"), "w", encoding="utf-8") as handle:
            handle.write("../..\n")
        with open(os.path.join(worktree, ".git"), "w", encoding="utf-8") as handle:
            handle.write("gitdir: %s\n" % pointer.replace(os.sep, "/"))
        with open(sibling, "w", encoding="utf-8") as handle:
            handle.write("// synthetic\n")

        check("WITNESS (N-fulltier-1107-02) a worktree's main checkout is read from git's own pointer",
              main_checkout(worktree) is not None
              and os.path.normcase(main_checkout(worktree)) == os.path.normcase(main))
        found = [path for path in js_original_candidates(worktree) if os.path.isfile(path)]
        check("WITNESS (N-fulltier-1107-02) the sibling beside the main checkout is found from a worktree elsewhere",
              [os.path.normcase(path) for path in found] == [os.path.normcase(sibling)])
        check("a main checkout (its .git a folder) and a folder with no .git are not worktrees",
              main_checkout(main) is None and main_checkout(scratch) is None)

        sink = io.StringIO()
        with contextlib.redirect_stdout(sink):
            code = splitter_difftest(0, candidates=[os.path.join(scratch, "no-such", "auto-learn.js")])
        check("(N-fulltier-1107-02) a difftest that cannot find the original exits DEGRADED, apart from a "
              "disagreement (1) and a pass (0)",
              code == DEGRADED_EXIT and code not in (0, 1) and "DEGRADED" in sink.getvalue())
    finally:
        shutil.rmtree(scratch, ignore_errors=True)
    return 1 if failures else 0


# The exit status of a difftest that compared nothing (N-fulltier-1107-02): not 0, because it did
# not pass, and not 1, because nothing disagreed. agentflow_classifier.py uses the same number for
# its own DEGRADED audit, so one release step can read both the same way.
DEGRADED_EXIT = 3
_SIBLINGS = ("ai-acolyte", "permission-wildcarding")


def main_checkout(repo):
    """The main checkout a git WORKTREE belongs to, or None when `repo` is not a linked worktree.

    Read from the files git itself writes rather than by running git: a worktree's `.git` is a
    file holding `gitdir: <main>/.git/worktrees/<name>`, and that directory's `commondir` names the
    main `.git` relative to it. Any surprise along the way answers None, never a guess.
    """
    try:
        with open(os.path.join(repo, ".git"), "r", encoding="utf-8") as handle:
            line = handle.readline().strip()
        if not line.startswith("gitdir:"):
            return None
        gitdir = os.path.normpath(os.path.join(repo, line[len("gitdir:"):].strip()))
        with open(os.path.join(gitdir, "commondir"), "r", encoding="utf-8") as handle:
            common = os.path.normpath(os.path.join(gitdir, handle.readline().strip()))
    except (OSError, ValueError):
        return None
    if os.path.basename(common).lower() != ".git":
        return None
    return os.path.dirname(common)


def js_original_candidates(repo=None):
    """Where the JS original may live, in the order tried.

    AGENTFLOW_JS_ORIGINAL (the auto-learn.js path) first, because a sibling checkout's name is
    somebody else's decision: the project was renamed permission-wildcarding -> ai-acolyte on
    2026-09-25 and this difftest, which had the old name hard-coded, exited DEGRADED on every run
    for four days without anything noticing (F019). Then both sibling names beside the MAIN
    checkout when this is a worktree, then under every ancestor.

    The main checkout is DERIVED (N-fulltier-1107-02). Worktrees moved out from beside the main
    checkout to a folder of their own, so none of the ancestor candidates reached the sibling, and
    the full tier at e20decd ended DEGRADED on this workstation unless the variable was set. Where
    worktrees live is as much somebody else's decision as the sibling's name, so it is read from
    git's own pointer rather than written down here.
    """
    candidates = []
    override = os.environ.get("AGENTFLOW_JS_ORIGINAL")
    if override:
        candidates.append(override)
    if repo is None:
        repo = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    main = main_checkout(repo)
    if main is not None:
        for sibling in _SIBLINGS:
            candidates.append(os.path.join(os.path.dirname(main), sibling, "src", "auto-learn.js"))
    # Every ancestor of the repository root, not only its parent: a git worktree of this repo can sit
    # deeper than the checkout the old path was written against, and the sibling still lives beside
    # the main checkout.
    ancestor = os.path.dirname(repo)
    for _depth in range(4):
        for sibling in _SIBLINGS:
            candidates.append(os.path.join(ancestor, sibling, "src", "auto-learn.js"))
        parent = os.path.dirname(ancestor)
        if parent == ancestor:
            break
        ancestor = parent
    return candidates


JS_BRIDGE = r"""
const fs = require('fs');
const path = process.argv[2];
const mod = require(process.argv[3]);
const cases = JSON.parse(fs.readFileSync(path, 'utf8'));
const out = cases.map((c) => mod.splitCommandSegments(c.command, c.shell));
process.stdout.write(JSON.stringify(out));
"""


def splitter_difftest(files, candidates=None):
    """Compare this port against the JS original it was ported from.

    Two implementations of one algorithm drift, and the drift is invisible: both
    produce a plausible segment list. So the original is run under node over the same
    inputs and the outputs must be identical.

    A mismatch prints the case INDEX and both segment counts, never the command text --
    the corpus is real transcript commands and this harness's standing rule is that
    command text is read to evaluate it and never printed.
    """
    if candidates is None:
        candidates = js_original_candidates()
    entry = next((path for path in candidates if os.path.isfile(path)), None)
    if entry is None:
        print("DEGRADED: cannot find the JS original. Tried:")
        for path in candidates:
            print("  " + path)
        print("  Set AGENTFLOW_JS_ORIGINAL to the auto-learn.js of the ai-acolyte checkout.")
        print("  This test compares against it and proves nothing without it.")
        return DEGRADED_EXIT

    cases = [{"command": c, "shell": s} for _l, c, s, _e in SPLITTER_CASES
             if c is not None]
    harvested = 0
    for path in sorted(glob.glob(CLAUDE_GLOB), key=os.path.getmtime)[-files:]:
        try:
            handle = open(path, "r", encoding="utf-8", errors="replace")
        except OSError:
            continue
        with handle:
            for line in handle:
                try:
                    record = json.loads(line)
                except ValueError:
                    continue
                content = record.get("message", {}).get("content")
                if not isinstance(content, list):
                    continue
                for block in content:
                    if not isinstance(block, dict) or block.get("type") != "tool_use":
                        continue
                    name = block.get("name")
                    if name not in ("Bash", "PowerShell"):
                        continue
                    command = (block.get("input") or {}).get("command")
                    if isinstance(command, str) and command.strip():
                        cases.append({
                            "command": command,
                            "shell": "powershell" if name == "PowerShell" else "bash",
                        })
                        harvested += 1

    import subprocess
    import tempfile
    handle, case_path = tempfile.mkstemp(suffix=".json")
    os.close(handle)
    bridge_path = case_path + ".js"
    try:
        with open(case_path, "w", encoding="utf-8") as out:
            json.dump(cases, out)
        with open(bridge_path, "w", encoding="utf-8") as out:
            out.write(JS_BRIDGE)
        try:
            # Bytes, NOT text=True. Real commands carry non-ASCII, and text=True
            # decodes with the locale codec -- cp1252 here -- which dies on the first
            # such byte. Same failure as the repo's own "pin StandardOutputEncoding"
            # source invariant, which exists because it shipped once as OCR mojibake.
            proc = subprocess.run(
                ["node", bridge_path, case_path, entry.replace("\\", "/")],
                capture_output=True, timeout=300)
        except (OSError, subprocess.SubprocessError) as exc:
            print("DEGRADED: could not run node (%s)." % exc)
            print("  This test compares against the JS original and proves nothing")
            print("  without it. It is NOT a pass.")
            return DEGRADED_EXIT
        if proc.returncode != 0:
            print("DEGRADED: node exited %d" % proc.returncode)
            print((proc.stderr or b"").decode("utf-8", "replace")[-600:])
            return DEGRADED_EXIT
        theirs = json.loads(proc.stdout.decode("utf-8", "strict"))
    finally:
        for path in (case_path, bridge_path):
            try:
                os.remove(path)
            except OSError:
                pass

    print("differential: %d cases (%d labelled + %d harvested from transcripts)"
          % (len(cases), len(cases) - harvested, harvested))
    if harvested == 0:
        print("DEGRADED: harvested ZERO real commands, so this ran only the same")
        print("  handful of cases the self-test already covers. Not a pass.")
        return DEGRADED_EXIT

    mismatches = 0
    for index, case in enumerate(cases):
        mine = split_command_segments(case["command"], case["shell"])
        if mine != theirs[index]:
            mismatches += 1
            if mismatches <= 10:
                print("  MISMATCH case %d (%s): port produced %d segment(s), "
                      "original produced %d" % (index, case["shell"], len(mine),
                                                len(theirs[index])))
    if mismatches:
        print("\n%d/%d MISMATCHED. The port and the original disagree." % (
            mismatches, len(cases)))
        return 1
    print("\nall %d agree with the JS original." % len(cases))
    return 0


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--files", type=int, default=120)
    parser.add_argument("--threshold", type=float, default=20.0)
    parser.add_argument("--selftest", action="store_true",
                        help="verify the compound-command splitter")
    parser.add_argument("--difftest", action="store_true",
                        help="compare the splitter against the JS original under node")
    parser.add_argument("--tiers", action="store_true",
                        help="score a MANAGED-tier-only predictor against the wide one, per mode")
    args = parser.parse_args()

    if args.selftest:
        # Each runs whatever the one before it answered: `or` would stop at the first failure and
        # hide whether the rest pass.
        results = [splitter_selftest(), matcher_selftest(), privacy_selftest(), difftest_plumbing_selftest()]
        return 1 if any(results) else 0
    if args.difftest:
        return splitter_difftest(args.files)

    buckets, sources = load_rules()
    domain_rules = sum(1 for key in buckets for pattern in buckets[key].get("WebFetch", ())
                       if pattern.startswith("domain:"))
    if domain_rules:
        print("note: %d WebFetch(domain:...) rule(s) loaded. This harness and the shipped C# matcher "
              "(modules/AgentFlow/PermissionRules.cs, since 2026-09-30, RA-011) both match them against "
              "the request host, so WebFetch verdicts here are the module's." % domain_rules)
    if BARE_RULES:
        print("note: %d paren-less rule(s) loaded (%s). Claude Code, this harness and the shipped C# matcher "
              "(modules/AgentFlow/PermissionRules.cs, since 2026-09-30, RA-011) match such a rule against "
              "every use of the tool, so verdicts here on those tools are the module's; before that date the "
              "C# compiled it as a literal that matched no call."
              % (len(BARE_RULES), ", ".join(sorted(set(BARE_RULES)))))
    if args.tiers:
        tier_report(sorted(glob.glob(CLAUDE_GLOB), key=os.path.getmtime)[-args.files:], buckets)
        return
    counts = {k: sum(len(v) for v in buckets[k].values()) for k in buckets}
    print("rules loaded from %d source(s): deny=%d ask=%d allow=%d"
          % (sources, counts["deny"], counts["ask"], counts["allow"]))
    if counts["ask"] == 0:
        print("  WARNING: zero ask rules. The managed policy's ask list is the one")
        print("  that forces prompts here; if it did not load, this whole")
        print("  measurement understates prompting and cannot be trusted.")

    paths = sorted(glob.glob(CLAUDE_GLOB), key=os.path.getmtime)[-args.files:]
    positives, slow_completions = [], []
    verdict_tally = collections.Counter()
    miss_roots = collections.Counter()
    total = 0

    by_mode = collections.defaultdict(lambda: collections.Counter())
    by_denial = collections.defaultdict(lambda: collections.Counter())

    for path in paths:
        for tool, wait, denial, result, root, mode, _input, _cwd in walk(path, buckets):
            total += 1
            verdict_tally[result] += 1
            bucket = by_mode[mode]
            bucket["calls"] += 1
            if fires(result):
                bucket["wouldPrompt"] += 1
            if denial == DENIAL_BY_RULE:
                # The only class the rule matcher is accountable for. A miss is anything the module
                # would not raise on: would-allow AND undecidable (F018).
                bucket["realPrompts"] += 1
                positives.append((tool, wait, result, root, mode))
                if not fires(result):
                    bucket["missed"] += 1
                    miss_roots[root or tool] += 1
            # EVERY kind is tabulated, the two DENIAL_NOT_A_PROMPT kinds included: the F020 wording
            # ("prints every kind it sees") was written while `interrupted` and `cancelled` were
            # filtered out before this table, so a corpus where one of them suddenly dominated would
            # have shown nothing here and read as "did not occur" (RA-015). They stay out of
            # `positives`, out of the hit-rate (printed as '-') and out of slow_completions.
            if denial is not None:
                by_denial[denial]["n"] += 1
                if denial not in DENIAL_NOT_A_PROMPT and fires(result):
                    by_denial[denial]["predicted"] += 1
            elif wait >= args.threshold:
                slow_completions.append((tool, wait, result, root))

    print("\nread %d transcripts, %d paired calls" % (len(paths), total))
    print("verdict over all calls: %s" % dict(verdict_tally))
    print("project-scope rule files that contributed rules: %d%s"
          % (len(PROJECT_FILES_WITH_RULES),
             "" if PROJECT_FILES_WITH_RULES else "  (none under any session's cwd; the module reads them per session)"))

    # The headline finding: the join is worth having in `default` and worthless in
    # `auto`, where a model-side classifier sits in front of the rules. Reproduced from
    # the transcripts rather than attributed by hand.
    print("\n" + "=" * 70)
    print("BY PERMISSION MODE -- does the rule set still predict anything?")
    print("=" * 70)
    print("  %-12s %8s %12s %6s %13s %11s %9s"
          % ("mode", "calls", "wouldPrompt", "%", "realPrompts", "precision",
             "recall"))
    for mode in sorted(by_mode, key=lambda m: -by_mode[m]["calls"]):
        row = by_mode[mode]
        predicted, real, missed = row["wouldPrompt"], row["realPrompts"], row["missed"]
        share = (100.0 * predicted / row["calls"]) if row["calls"] else 0.0
        precision = ("%.2f%%" % (100.0 * real / predicted)) if predicted else "-"
        recall = ("%.0f%%" % (100.0 * (real - missed) / real)) if real else "-"
        print("  %-12s %8d %12d %5.0f%% %13d %11s %9s"
              % (mode, row["calls"], predicted, share, real, precision, recall))
    # Recall HAS to be read per mode. The rule join is only ever claimed to work
    # outside auto, and this corpus is ~96% auto, so a single pooled recall figure
    # measures the rules against a population where a model-side classifier -- not the
    # rules -- decided every prompt. Pooling them understates the feature by
    # construction, which is a different mistake from the feature not working.
    if "unknown" in by_mode:
        print("\n  'unknown' means no user turn preceded the call in that transcript,")
        print("  so no mode could be carried forward. It is not a mode the agent has.")

    print("\n" + "=" * 70)
    print("BY DENIAL KIND -- what the transcript says actually caused each block")
    print("=" * 70)
    print("  %-18s %6s %12s %9s   %s"
          % ("kind", "n", "wouldPrompt", "hit-rate", "whose job it is"))
    labels = {
        DENIAL_BY_RULE: "the rule matcher's -- this is the number that judges it",
        DENIAL_BY_AUTOMODE: "a model-side gate's; rules cannot predict these",
        DENIAL_BY_AUTOMODE_UNAVAILABLE: "that gate's OUTAGE (its model timed out); no prompt, rules cannot predict these",
        DENIAL_BY_HUMAN: "nobody's; a human may decline a call the rules allow",
    }
    for kind in DENIAL_NOT_A_PROMPT:
        labels[kind] = "not a prompt (the user interrupted or cancelled); counted, excluded from recall"
    # The default names what happened -- a kind this file has no constant for was still TABULATED as a
    # denial above -- instead of 'not a prompt', which read as a classification the code had not made
    # (F020: automode-unavailable sat in that row for two weeks).
    for kind in sorted(by_denial, key=lambda k: -by_denial[k]["n"]):
        row = by_denial[kind]
        if kind in DENIAL_NOT_A_PROMPT:
            print("  %-18s %6d %12s %9s   %s" % (kind, row["n"], "-", "-", labels[kind]))
            continue
        rate = ("%.0f%%" % (100.0 * row["predicted"] / row["n"])) if row["n"] else "-"
        print("  %-18s %6d %12d %9s   %s"
              % (kind, row["n"], row["predicted"], rate,
                 labels.get(kind, "UNCLASSIFIED kind, tabulated as a denial: add it to the constants")))
    if not by_denial.get(DENIAL_BY_RULE, {}).get("n"):
        print("\n  DEGRADED: zero permission-rule denials in this sample, so the one")
        print("  class the matcher is accountable for is absent and its recall is")
        print("  unmeasured here. Widen --files.")

    print("\n" + "=" * 70)
    print("RECALL -- calls a PERMISSION RULE blocked (n=%d)" % len(positives))
    print("=" * 70)
    if not positives:
        print("  no ground truth in this sample; widen --files")
        return 0
    by_verdict = collections.Counter(v for _, _, v, _, _ in positives)
    for verdict, count in by_verdict.most_common():
        flag = "" if fires(verdict) else "   <-- MISSED"
        print("  %-12s %d%s" % (verdict, count, flag))
    # The same rule the display uses one line up: a positive the module would not raise on is a
    # miss, whichever non-firing verdict it got. This counted would-allow alone (F018).
    missed = sum(count for verdict, count in by_verdict.items() if not fires(verdict))
    print("\n  recall: %d/%d (%.0f%%) correctly predicted to prompt (shipped semantics: a call the "
          "rules cannot address is undecidable and never raised)"
          % (len(positives) - missed, len(positives),
             100.0 * (len(positives) - missed) / len(positives)))
    if miss_roots:
        print("  missed roots: %s" % dict(miss_roots))

    print("\n" + "=" * 70)
    print("FILTERING -- completions over %.0fs that currently false-alarm (n=%d)"
          % (args.threshold, len(slow_completions)))
    print("=" * 70)
    fb = collections.Counter(v for _, _, v, _ in slow_completions)
    for verdict, count in fb.most_common():
        print("  %-12s %-6d %s" % (verdict, count,
                                   "still fires" if fires(verdict) else "suppressed"))
    # Suppressed = every completion the module would not raise on; undecidable calls (a slow Agent
    # or AskUserQuestion) were counted as 'still fires' here while the module never raises on them
    # (F018: 12% of this section).
    survivors = sum(count for verdict, count in fb.items() if fires(verdict))
    caught = sum(1 for _, w, v, _, _ in positives
                 if w >= args.threshold and fires(v))
    print("\n  false alarms: %d -> %d  (%.0f%% suppressed)"
          % (len(slow_completions), survivors,
             100.0 * (len(slow_completions) - survivors) / max(1, len(slow_completions))))
    print("  real prompts still caught at this threshold: %d" % caught)
    if caught:
        before = len(slow_completions) / max(1, sum(
            1 for _, w, _, _, _ in positives if w >= args.threshold))
        print("  false-per-real: %.0f -> %.0f" % (before, survivors / caught))
    return 0


if __name__ == "__main__":
    sys.exit(main())
