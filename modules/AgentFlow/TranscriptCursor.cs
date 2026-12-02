using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>
    /// Everything a transcript reader has to remember between records.
    ///
    /// Extracted so the whole-file reader and the incremental cursor can share ONE fold. That is
    /// the point: two implementations of "what does this record mean" would have to be kept in
    /// agreement by a test, and this way they cannot disagree, because there is only one. The
    /// differential test below then measures the thing that CAN differ -- where the byte stream was
    /// cut -- rather than re-deriving the parser twice.
    /// </summary>
    internal sealed class FoldState
    {
        public readonly Dictionary<string, OutstandingCall> Pending =
            new Dictionary<string, OutstandingCall>(StringComparer.Ordinal);

        /// <summary>Claude's `permissionMode`, or Codex's `approval_policy`. Carried forward
        /// POSITIONALLY: a Claude permission-mode record has no timestamp, so file order is the
        /// only ordering there is.</summary>
        public string Mode;
        public string Cwd;
        /// <summary>Claude's `entrypoint` or Codex's `session_meta.originator`, raw, last writer
        /// wins. See <see cref="AgentSession.Host"/>.</summary>
        public string Host;
        /// <summary>A Codex rollout's newest usage limits, last writer wins (1.10.0). Replaced on each record, never
        /// mutated, so a snapshot may share it. See <see cref="AgentSession.CodexLimits"/>.</summary>
        public CodexLimitReading CodexLimits;
        public bool SawAnyCall;

        /// <summary>Calls completed since the last snapshot drained this. Not the whole history:
        /// the module tallies each call id once and remembers that it has, so a completed call is
        /// only interesting on the tick it completes.</summary>
        public readonly List<OutstandingCall> CompletedSinceSnapshot = new List<OutstandingCall>();

        /// <summary>The byte just past the record being folded, set by the cursor before each fold
        /// and left at zero by the whole-file reader. Stamped onto a call when it completes, so a
        /// resumed cursor can tell a completion it tallied before from one it has not. See
        /// <see cref="OutstandingCall.CompletedAtByte"/>.</summary>
        public long RecordEnd;

        public void Reset()
        {
            Pending.Clear();
            CompletedSinceSnapshot.Clear();
            Mode = null;
            Cwd = null;
            // A replaced file is a different session, and it may not name an app at all: the old
            // file's app must not be carried onto it.
            Host = null;
            // ...and the old file's usage figures are another session's, so they go too.
            CodexLimits = null;
            SawAnyCall = false;
            RecordEnd = 0;
        }

        public void Complete(string id)
        {
            OutstandingCall finished;
            if (Pending.TryGetValue(id, out finished))
            {
                finished.CompletedAtByte = RecordEnd;
                CompletedSinceSnapshot.Add(finished);
            }
            Pending.Remove(id);
        }
    }

    /// <summary>
    /// What a cursor leaves behind when its transcript drops out of the active window: enough to
    /// resume the TALLY, not the fold. The offset says how far the previous cursor had committed
    /// when it went, and the creation time and head say whether the file that comes back is still
    /// the file that offset was about. See <see cref="SessionCache"/>.
    /// </summary>
    internal sealed class RetiredCursor
    {
        public long Offset;
        public DateTime CreatedUtc;
        public byte[] Head;
    }

    /// <summary>
    /// One append-only transcript, read forward from wherever we stopped last time.
    ///
    /// THE PROBLEM THIS SOLVES. The reader used to open every active transcript at byte zero on
    /// every 10-second tick and re-parse the whole thing. Measured on the maintainer's box
    /// 2026-09-21: 44.7 MB and 15,947 records, re-read six times a minute, to learn about the few
    /// hundred bytes that had been appended. That is O(history) work for O(new bytes) of
    /// information, and it grew all day.
    ///
    /// WHY BYTES AND NOT StreamReader.ReadLine. A StreamReader buffers ahead, so its underlying
    /// stream Position after a line is not that line's end and cannot be stored as a resume point.
    /// This scans for the newline BYTE (0x0A) instead, which is safe in UTF-8 by construction: a
    /// continuation byte is 0x80-0xBF and a lead byte is 0xC0 or above, so 0x0A can never occur
    /// inside a multi-byte character. That is what makes "split the stream anywhere" safe, and it
    /// is why the mid-character case in the differential test can never fail rather than merely
    /// happening not to.
    ///
    /// THE OFFSET ONLY EVER ADVANCES PAST A COMPLETE LINE. The largest record measured on that box
    /// is 1.3 MB, which cannot be written atomically, so reading while the agent is mid-write is
    /// ordinary rather than exotic. A partial tail is left unconsumed and picked up next tick, well
    /// inside the 30-second stall threshold.
    /// </summary>
    internal sealed class TranscriptCursor
    {
        /// <summary>Read granularity. Large enough that a quiet tick is one syscall, small enough
        /// that a cold 44 MB read does not allocate 44 MB.</summary>
        private const int ChunkBytes = 64 * 1024;

        /// <summary>A guard, not a tuning knob: a single line longer than this is not a transcript
        /// record, it is a runaway or a corrupted file, and buffering it would be the bug.</summary>
        private const int MaxLineBytes = 16 * 1024 * 1024;

        /// <summary>
        /// How much of the file head identifies it.
        ///
        /// MEASURED on this machine's 952 real transcripts, because the first value here was
        /// reasoned to and was wrong. Distinct heads by prefix length:
        ///
        ///    64 B   422 of 952 -- one prefix shared by 104 files, another by 90
        ///   128 B   952 of 952
        ///   256 B   952 of 952
        ///
        /// 64 bytes is not a fingerprint on this corpus, it is a format banner: Claude records
        /// open with a fixed key order, so `{"parentUuid":null,"isSidechain":...` is most of the
        /// budget before anything session-specific appears. 128 is where every file separates;
        /// 256 is that with a doubling of margin, and it is still one buffered read.
        /// </summary>
        private const int HeadBytes = 256;

        private readonly string _path;
        private readonly string _agent;
        private readonly FoldState _state = new FoldState();

        private long _offset;
        private DateTime _createdUtc;
        private bool _seenOnce;

        /// <summary>
        /// The read buffers, ONE set per cursor (RA-051). Consume allocated a 64 KB chunk and a
        /// MemoryStream per call -- once per grown-or-touched transcript per tick, the path that
        /// reads nothing included -- so a window of twenty transcripts churned 1.3 MB of gen-0
        /// garbage every ten seconds for no bytes read. Allocated on first use, so a cursor whose
        /// transcript is never read costs nothing; the stream is reset, not recreated, between
        /// calls. One thread touches a cursor (the tick worker), like the fold state beside it.
        /// </summary>
        private byte[] _chunk;
        private MemoryStream _line;

        /// <summary>How many chunk buffers every cursor in this process has allocated, so the
        /// self-test can assert ONE per cursor across its reads rather than one per read.</summary>
        private static int _chunkAllocations;
        internal static int ChunkAllocationsForSelfTest { get { return _chunkAllocations; } }

        /// <summary>
        /// The last write time we actually observed, kept for ONE job: it is what a FAILED stat
        /// reports instead of "now". Returning DateTime.UtcNow from a transient IO error restarted
        /// the idle clock, so a genuinely stalled agent read as Working every time its transcript
        /// was briefly unreadable -- the failure mode being watched for was erased by the act of
        /// failing to look.
        ///
        /// It is NOT how a replacement of exactly the current length is noticed, though it once
        /// was: that check compares the stat against <see cref="_checkedUtc"/>, the write time a
        /// read last got through at. This field records every write time observed, including
        /// one whose open failed, so comparing against it is the F-A11 defect: a same-length
        /// replacement behind one failed open was never opened again.
        /// </summary>
        private DateTime _writtenUtc = DateTime.UtcNow;

        /// <summary>
        /// The first bytes of the file we are resuming into, so a replacement is detectable.
        ///
        /// Creation time alone is NOT enough, and believing it would be the subtle bug here. NTFS
        /// FILE TUNNELLING re-gives a recreated file its predecessor's creation timestamp when the
        /// name is reused within about fifteen seconds, so "same name, same creation time" does not
        /// mean "same file". A replacement that is also SHORTER is caught by the length check; one
        /// that is longer or equal would otherwise be resumed into at a stale offset, splicing the
        /// tail of one file onto the state of another.
        ///
        /// Compared whenever the file is opened at all, which is when it grew OR when it was
        /// written without growing -- never on a quiet tick, where the stat is the only syscall.
        /// </summary>
        private byte[] _head;

        /// <summary>
        /// Completions whose record ends at or below this byte were handed out by an earlier cursor
        /// on this path and are not handed out again. Zero the first time a file is seen.
        ///
        /// THE DEFECT THIS CLOSES (F058). Both bounds in this module keyed on "in the active window
        /// this tick": a transcript quiet for fifteen minutes lost its cursor AND every counted key
        /// for its session. The next write brought it back, a fresh cursor folded the whole file
        /// from byte zero, every paired call landed in CompletedSinceSnapshot again, and
        /// ApprovedSince found none of the keys -- so a session resumed after lunch re-tallied up to
        /// 2000 calls, the log repeated its "approved N call(s)" line for work already recorded, and
        /// the approvals card was flushed with pre-lunch commands stamped with their old times.
        ///
        /// The fold IS redone -- Mode, Cwd and the pending calls are needed to judge the session --
        /// and only the tally must not repeat, so what outlives the window is one offset plus the
        /// identity that says the offset is still about this file. The rejected alternative was to
        /// keep every cursor alive while its file exists, which fixes the same thing at the cost of
        /// a fold state per session touched since launch and gives up the "bounded by what the
        /// tick can see" idiom the rest of this module holds to on purpose.
        /// </summary>
        private long _tallyFloor;

        /// <summary>
        /// How far the last read got: the committed offset plus the unfinished line after it, or the offset alone when the
        /// file ended on a newline (F-A20). The offset only ever stops at a newline, so a transcript whose last record is
        /// unfinished stays longer than the offset on every poll, and "length past the offset" alone reopened the file and
        /// read that tail again every ten seconds for as long as the file sat in the window: a 64 KiB tail was 64 KiB of
        /// reads per poll, and a runaway line up to 16 MiB. A poll now reads when the file's length differs from where the
        /// last read stopped (or it was written without changing length), so an unchanged tail costs the stat alone, like
        /// any quiet tick, and the tail is read again only once the file changes.
        /// </summary>
        private long _readTo;

        /// <summary>
        /// The write time whose content a read last got through to the end (F-A11). The same-length check compares the
        /// stat against THIS, not against <see cref="_writtenUtc"/>, which records every write time observed. A poll that
        /// saw a new write time and could not open the file (another process holding it without read sharing) swallowed
        /// the failure, and the write time was recorded all the same, so the next poll saw the same length and the same
        /// write time and never opened the file again: a same-length replacement behind one failed open kept reporting the
        /// old session until the next append. Now only a read that got through retires a write time.
        /// </summary>
        private DateTime _checkedUtc;

        /// <summary>Test seam (F-A20): the bytes this cursor's reads have returned past the head, summed.</summary>
        private long _bytesRead;
        internal long BytesReadForSelfTest { get { return _bytesRead; } }

        internal TranscriptCursor(string path, string agent)
        {
            _path = path;
            _agent = agent;
        }

        /// <summary>
        /// Resume the TALLY of a transcript this cache had retired. The fold restarts at byte zero;
        /// the identity (creation time, head) is carried so every reset check below still applies,
        /// and a file that was truncated, replaced or rewritten while it was away clears the floor
        /// rather than under-counting the file that took its name.
        /// </summary>
        internal TranscriptCursor(string path, string agent, RetiredCursor retired)
            : this(path, agent)
        {
            if (retired == null) return;
            _tallyFloor = retired.Offset;
            _createdUtc = retired.CreatedUtc;
            _head = retired.Head;
            _seenOnce = true;
        }

        /// <summary>What to keep of this cursor once its transcript has left the window.</summary>
        internal RetiredCursor Retire()
        {
            return new RetiredCursor
            {
                Offset = Math.Max(_offset, _tallyFloor),
                CreatedUtc = _createdUtc,
                Head = _head,
            };
        }

        // No Path accessor: SessionCache keys cursors by the path string itself and no test read it, the same
        // reasoning that removed AgentSession.Path (F056). Snapshot and Stat still read _path.

        /// <summary>Test seam: how far into the file the cursor has committed to.</summary>
        internal long Offset { get { return _offset; } }

        /// <summary>
        /// Fold in whatever has been appended, and hand back an immutable view of the session.
        ///
        /// The snapshot matters more than it looks. `Detection` holds a live reference to its
        /// `AgentSession` and that reference crosses to the UI thread, so handing out the cursor's
        /// own mutable state would have the poll worker rewriting an object the UI is reading.
        /// Everything returned here is either a fresh list or an immutable scalar.
        ///
        /// <paramref name="resetReason"/> is non-null when the cursor had to start over. Rare, and
        /// never silent: a reset means something happened to the file, and "AgentFlow forgot this
        /// session" with no reason recorded is indistinguishable from a bug.
        /// </summary>
        internal AgentSession Advance(out string resetReason)
        {
            resetReason = null;

            long length;
            DateTime createdUtc, writtenUtc;
            if (!Stat(out length, out createdUtc, out writtenUtc))
            {
                // Gone or unreadable. Report what we already folded rather than inventing an empty
                // session: a transcript that vanishes mid-poll has not un-happened. The LAST KNOWN
                // write time, not now -- see _writtenUtc.
                return Snapshot(_writtenUtc);
            }

            if (_seenOnce)
            {
                // Against the tally floor too: a resumed cursor reads from zero, and the file it
                // resumes into must still reach where the retired one had got to.
                long committed = Math.Max(_offset, _tallyFloor);
                if (length < committed)
                    resetReason = "it was truncated (" + length.ToString(Culture) + " bytes, cursor was at "
                                  + committed.ToString(Culture) + ")";
                else if (createdUtc != _createdUtc)
                    resetReason = "it was replaced (a different file now has this name)";
            }

            if (resetReason != null)
            {
                _state.Reset();
                _offset = 0;
                _readTo = 0;
                _head = null;
                _tallyFloor = 0;
            }
            _createdUtc = createdUtc;
            _seenOnce = true;

            // Grew: read the new bytes, and verify identity on the way past. Measured against where the last read
            // STOPPED, not the committed offset, so an unfinished last record is not read again on every poll (F-A20);
            // a length that differs from it either way (longer, or a tail cut back) is read again from the offset.
            // Same length but TOUCHED: nothing to read, yet the file may have been swapped for a
            // same-sized one. Verify identity alone, which is the only way that case is ever seen.
            bool grew = length > _offset && length != _readTo;
            bool touchedWithoutGrowing =
                !grew && _readTo > 0 && resetReason == null && writtenUtc != _checkedUtc;
            if (grew || touchedWithoutGrowing)
            {
                bool readThrough;
                string swapped = Consume(length, out readThrough);
                if (swapped != null && resetReason == null) resetReason = swapped;
                // Only a read that got through retires this write time (F-A11); after a failed one the next poll asks again.
                if (readThrough) _checkedUtc = writtenUtc;
            }
            _writtenUtc = writtenUtc;
            return Snapshot(writtenUtc);
        }

        private static readonly System.Globalization.CultureInfo Culture =
            System.Globalization.CultureInfo.InvariantCulture;

        private bool Stat(out long length, out DateTime createdUtc, out DateTime writtenUtc)
        {
            length = 0;
            createdUtc = default(DateTime);
            writtenUtc = DateTime.UtcNow;
            try
            {
                var info = new FileInfo(_path);
                if (!info.Exists) return false;
                length = info.Length;
                createdUtc = info.CreationTimeUtc;
                writtenUtc = info.LastWriteTimeUtc;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>
        /// Read from the committed offset to <paramref name="length"/>, folding whole lines and
        /// leaving any partial tail for next time. Returns a reset reason when the file turned out
        /// not to be the one we were resuming into; null on the ordinary path.
        /// <paramref name="readThrough"/> is true only when the file was opened and read to the end
        /// without an exception; Advance retires the write time (_checkedUtc) on that alone (F-A11).
        ///
        /// Also called when the file was written without changing length. With length == _offset
        /// there is nothing to read and the identity check is the whole point of the call; with an
        /// unfinished last record after the offset (F-A20), that tail is read again from the offset.
        /// </summary>
        private string Consume(long length, out bool readThrough)
        {
            string swapped = null;
            readThrough = false;
            // Bytes committed, always ending on a newline. Out here, and committed in the finally below, because a read can
            // fail AFTER it has folded whole lines (F-A21): a chunk read that throws an IOException part-way through the
            // file (a byte-range lock, a network share that drops) used to skip the one commit at the end, so the next read
            // folded those lines a second time from the old offset. While the cursor lived, the module's counted-keys set
            // hid the repeat; once the session left the window before a read got through, the retired offset was the stale
            // one, the keys were pruned, and the resumed cursor handed the same completions out again: the approvals count
            // and the approvals card repeated them.
            long consumed = 0;
            long pendingBytes = 0;             // bytes of the unfinished line after `consumed`, not yet committed
            try
            {
                // ReadWrite share for the same reason the whole-file reader needs it: the agent
                // holds this file open for append, and a plain open would throw a sharing violation.
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                                                   FileShare.ReadWrite | FileShare.Delete))
                {
                    // Identity first, while the handle is open and it is nearly free.
                    byte[] head = ReadHead(stream, length);
                    if (_head != null && !SameHead(_head, head))
                    {
                        _state.Reset();
                        _offset = 0;
                        _tallyFloor = 0;
                        swapped = "its first bytes changed, so it is a different file reusing the name";
                    }
                    _head = head;

                    stream.Seek(_offset, SeekOrigin.Begin);

                    // ONE set of read buffers per CURSOR, not one per call (RA-051). Allocated on first
                    // use, so a cursor whose transcript never grows costs nothing.
                    if (_chunk == null)
                    {
                        _chunk = new byte[ChunkBytes];
                        System.Threading.Interlocked.Increment(ref _chunkAllocations);
                    }
                    if (_line == null) _line = new MemoryStream();
                    byte[] chunk = _chunk;
                    MemoryStream line = _line;
                    line.SetLength(0);
                    line.Position = 0;
                    long remaining = length - _offset;

                    while (remaining > 0)
                    {
                        int want = remaining < chunk.Length ? (int)remaining : chunk.Length;
                        int got = stream.Read(chunk, 0, want);
                        if (got <= 0) break;
                        remaining -= got;
                        _bytesRead += got;

                        for (int i = 0; i < got; i++)
                        {
                            if (chunk[i] != (byte)'\n')
                            {
                                // A line this long is not a record. Drop it rather than buffer it. The offset moves
                                // past it only once its newline arrives; until then the bytes after the offset are
                                // read again when the file changes, not on every poll (_readTo, F-A20).
                                if (pendingBytes < MaxLineBytes) line.WriteByte(chunk[i]);
                                pendingBytes++;
                                continue;
                            }

                            // Where this record ENDS, in the file, for the completion stamp; set
                            // before the fold so Complete() can read it.
                            _state.RecordEnd = _offset + consumed + pendingBytes + 1;
                            if (pendingBytes <= MaxLineBytes) FoldLine(line);
                            line.SetLength(0);
                            consumed += pendingBytes + 1;   // the line plus its newline
                            pendingBytes = 0;
                        }
                    }
                    readThrough = true;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                // Every whole line folded is committed, however the read ended (F-A21). The partial line after the last
                // newline is not, so the next read starts at its first byte, and the completion stamps set above were
                // absolute (offset at entry + consumed), so they agree with the offset committed here.
                _offset += consumed;
                // ...and where this read stopped, so a poll that finds the same length does not read that tail again
                // (F-A20). A read that failed stops short of the length, so the next poll still retries it.
                _readTo = _offset + pendingBytes;
            }
            return swapped;
        }

        private static byte[] ReadHead(FileStream stream, long length)
        {
            int want = length < HeadBytes ? (int)length : HeadBytes;
            var head = new byte[want];
            stream.Seek(0, SeekOrigin.Begin);
            int read = 0;
            while (read < want)
            {
                int got = stream.Read(head, read, want - read);
                if (got <= 0) break;
                read += got;
            }
            if (read == want) return head;
            var shorter = new byte[read];
            Array.Copy(head, shorter, read);
            return shorter;
        }

        private static bool SameHead(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            // A file that has GROWN past a short head is not a different file: compare only
            // the overlap, or every transcript would look replaced on its second read.
            int n = a.Length < b.Length ? a.Length : b.Length;
            for (int i = 0; i < n; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private void FoldLine(MemoryStream line)
        {
            if (line.Length == 0) return;                      // blank line, as the old reader did
            // Straight from the bytes, folded inside the parser's own using: no UTF-16 copy, no
            // transcode back, no clone. See TranscriptReader.TryFoldBytes for what that replaced.
            TranscriptReader.TryFoldBytes(line.GetBuffer(), (int)line.Length, _agent, _state);
        }

        private AgentSession Snapshot(DateTime writtenUtc)
        {
            var session = new AgentSession
            {
                Agent = _agent,
                SessionId = System.IO.Path.GetFileNameWithoutExtension(_path),
                Cwd = _state.Cwd,
                Mode = _state.Mode,
                Host = _state.Host,
                CodexLimits = _state.CodexLimits,
                SawAnyCall = _state.SawAnyCall,
                LastWriteUtc = writtenUtc,
            };
            foreach (OutstandingCall call in _state.Pending.Values) session.Outstanding.Add(call);
            // A completion at or below the tally floor was already handed out by the cursor this one
            // resumed from; handing it out again is the double count F058 is about.
            foreach (OutstandingCall call in _state.CompletedSinceSnapshot)
                if (call.CompletedAtByte > _tallyFloor) session.NoteCompleted(call);
            _state.CompletedSinceSnapshot.Clear();
            return session;
        }
    }

    /// <summary>
    /// The live cursors, one per transcript, pruned to whatever is still inside the active window.
    ///
    /// Bounded the same way every other set in this module is: against what the current tick can
    /// see on disk, not against process uptime. That is the idiom `_approvalsCounted` and
    /// `NotifyBudget.Retain` already use, and it is why a machine that has run a hundred sessions
    /// today holds cursors for the one or two still being written.
    /// </summary>
    internal sealed class SessionCache
    {
        private readonly Dictionary<string, TranscriptCursor> _cursors =
            new Dictionary<string, TranscriptCursor>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The parsed permission-rule files, kept between ticks beside the cursors and for
        /// the same reason: a tick should cost O(what changed), and a settings file changes when the
        /// user edits it, not every ten seconds. See <see cref="RuleCache"/>.</summary>
        internal readonly RuleCache Rules = new RuleCache();

        /// <summary>
        /// Where the tally of a transcript that has left the window stopped, keyed by path, so the
        /// cursor that resumes it does not count its history again (F058). This set outlives the
        /// window by design -- that is its whole job -- and is bounded by the files on disk instead:
        /// an entry whose transcript is gone has nothing left to resume, and <see cref="Retain"/>
        /// drops it. One offset and a 256-byte head per retired path, not a fold state.
        /// </summary>
        private readonly Dictionary<string, RetiredCursor> _retired =
            new Dictionary<string, RetiredCursor>(StringComparer.OrdinalIgnoreCase);

        internal int Count { get { return _cursors.Count; } }

        /// <summary>Test seam: retired tallies waiting for their transcript to come back.</summary>
        internal int RetiredCount { get { return _retired.Count; } }

        /// <summary>Test seam (N-agentflow-enhancements-01): the bytes every live cursor has folded, summed. A tick
        /// that folded a transcript which grew moves it, and one that did not read leaves it where it was, so
        /// SelfCheckTickBeat counts folds by it. Read on the self-test's own thread, after an inline tick.</summary>
        internal long FoldedBytesForSelfTest
        {
            get
            {
                long total = 0;
                foreach (TranscriptCursor cursor in _cursors.Values) total += cursor.Offset;
                return total;
            }
        }

        internal TranscriptCursor For(string path, string agent)
        {
            TranscriptCursor cursor;
            if (_cursors.TryGetValue(path, out cursor)) return cursor;
            RetiredCursor retired;
            if (_retired.TryGetValue(path, out retired))
            {
                _retired.Remove(path);
                cursor = new TranscriptCursor(path, agent, retired);
            }
            else
            {
                cursor = new TranscriptCursor(path, agent);
            }
            _cursors[path] = cursor;
            return cursor;
        }

        /// <summary>Retire the cursors of transcripts no longer in the active window, and forget the
        /// retired ones whose file is gone.</summary>
        internal void Retain(ICollection<string> livePaths)
        {
            if (livePaths == null) return;
            var drop = new List<string>();
            foreach (string path in _cursors.Keys)
                if (!livePaths.Contains(path)) drop.Add(path);
            foreach (string path in drop)
            {
                _retired[path] = _cursors[path].Retire();
                _cursors.Remove(path);
            }
            // One stat per retired path per tick. A file that no longer exists cannot come back
            // under this name as the same file, so its floor would only ever be wrong.
            //
            // DECLINED as a cost worth bounding further (R-008, 2026-09-30). The set grows with the
            // sessions seen since launch, and on this box transcripts persist for months, so "files
            // on disk" sits far above the live set -- but MEASURED, File.Exists over 200 present and
            // 200 absent transcript paths in a fresh process, three runs: 26.8 / 30.4 / 27.3 us per
            // path on a quiet box (present 6.5-7.6 ms, absent 3.7-4.5 ms per 200), 34-122 us per path
            // with nine other lanes building. A day of a hundred sessions is 3-12 ms per ten-second
            // tick, on the pool worker. Expiring entries by age would reopen F058 for a session
            // resumed after the cut-off, which is the defect this set exists to close.
            var gone = new List<string>();
            foreach (string path in _retired.Keys)
                if (!SafeExists(path)) gone.Add(path);
            foreach (string path in gone) _retired.Remove(path);
        }

        private static bool SafeExists(string path)
        {
            try { return File.Exists(path); } catch { return false; }
        }
    }
}
