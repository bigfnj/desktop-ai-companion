using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace DesktopAICompanion.Tools.ShimejiConvert.Shimeji
{
    /// <summary>
    /// Decodes an Android-Shimeji bundle sprite (a WebP with alpha) into a <see cref="System.Drawing.Bitmap"/>
    /// the existing compositor understands.
    ///
    /// WebP is decoded through the bundled reference decoder (native/dwebp.exe, libwebp -- see the NOTICE beside
    /// it), NOT through WIC: the Windows Imaging Component's WebP codec decodes to opaque BGR32 on some machines
    /// and silently drops the alpha channel, which turned a converted pet's transparent background into an
    /// opaque black box. dwebp streams its decode to stdout as a PAM -- a seven-line header and the raw RGBA
    /// samples -- which is copied straight into the bitmap. It used to stream a PNG instead, which cost a full
    /// deflate on dwebp's side and a WIC PNG decode on this side for every distinct sprite, both existing only
    /// as transport (measured in the audit at 7-10 ms per cartoon sprite and ~35 ms per noisy one on the dwebp
    /// half alone, once per distinct sprite of an import); the PAM carries the same bytes with neither (F460).
    /// PNG/JPEG inputs (used by the self-tests) still go through WIC, which decodes PNG alpha faithfully.
    ///
    /// Deliberately no NuGet/managed-native dependency; the one small, self-contained, BSD-licensed exe is the
    /// least-surprising way to get correct WebP alpha on any Windows box without a Store codec.
    /// </summary>
    public static class WebPLoader
    {
        /// <summary>A loader (matching <see cref="SpriteSheetBuilder"/>'s <c>Func&lt;string,Bitmap&gt;</c>) that
        /// reads a pose image name like "/0005.webp" from <paramref name="spritesDir"/> and decodes it.</summary>
        public static Func<string, Bitmap> ForDirectory(string spritesDir)
        {
            Func<string, long, Bitmap> within = ForDirectoryWithin(spritesDir);
            return image => within(image, long.MaxValue);
        }

        /// <summary>As <see cref="ForDirectory"/>, for <see cref="SpriteSheetBuilder"/>'s budget-aware Build: the second
        /// argument is the pixels the combined budget has left, and a sprite whose declared size needs more is refused
        /// (<see cref="SpritePixelBudgetException"/>) before it is decoded (N-tick-decode-pixel-budget-01).</summary>
        internal static Func<string, long, Bitmap> ForDirectoryWithin(string spritesDir)
        {
            if (string.IsNullOrEmpty(spritesDir)) throw new ArgumentNullException("spritesDir");
            return delegate(string image, long maximumPixels)
            {
                System.Threading.Interlocked.Increment(ref LoaderEntries);
                // The name comes from the manifest's filePattern, so it is held to the sprites folder as the
                // basePath is held to the bundle (BundleConverter.TryResolveSpritesDir): Path.Combine alone let a
                // pattern such as "../../x/%04d.webp" or "C:/x/%d.png" open any file the user can read.
                string reason;
                string path = ContainedPath(spritesDir, image, out reason);
                if (path == null) throw new InvalidDataException("Sprite path '" + image + "' refused: " + reason);
                if (!File.Exists(path)) throw new FileNotFoundException("Sprite not found: " + path);
                return Decode(path, maximumPixels);
            };
        }

        /// <summary>
        /// <paramref name="relative"/> joined under <paramref name="root"/> as a full path, or null with the reason
        /// when the full path does not sit under the root. Leading separators are read as root-relative, as a pose
        /// image name ("/0005.webp") always has been, so "//host/share" is a folder of the bundle rather than a
        /// share; a drive-qualified value is rooted, so Path.Combine returns it whole and it lands outside; a ".."
        /// that climbs out lands outside once GetFullPath has resolved it. ONE test, on the resolved path, rather
        /// than a list of text shapes beside it: each shape test was redundant with this one, so no input could
        /// show one of them missing.
        ///
        /// A path that is contained by its TEXT can still leave the root on disk: a junction or symbolic link
        /// inside the bundle (a "sprites" folder that is a junction to another folder) sits under the root by
        /// name and reads wherever it points (N-bd-converter-1-01). So every segment below the root that exists
        /// is refused when it is a reparse point, the walk TickPackEmitter.SafeEntry does for a pack. It starts
        /// BELOW the root rather than at the drive as SafeEntry's does: the root is the folder the user picked (or
        /// the one their archive was extracted to), and a profile folder redirected through a junction above it
        /// reaches nothing the user did not choose. The sprites folder is checked here when the basePath is
        /// resolved, and each sprite below it when the loader resolves the name, so together they cover the
        /// bundle folder down to the file.
        /// </summary>
        internal static string ContainedPath(string root, string relative, out string reason)
        {
            reason = null;
            string text = (relative ?? "").Replace('\\', '/').TrimStart('/');
            string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string joined = text.Length == 0 ? full
                : Path.GetFullPath(Path.Combine(full, text.Replace('/', Path.DirectorySeparatorChar)));
            if (!string.Equals(joined, full, StringComparison.OrdinalIgnoreCase)
                && !joined.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                reason = "it resolves outside the bundle";
                return null;
            }
            string current = full;
            foreach (string part in joined.Substring(full.Length).Split(
                new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((Directory.Exists(current) || File.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    reason = "it passes through a junction or symbolic link ('" + part + "'), which can point outside the bundle";
                    return null;
                }
            }
            return joined;
        }

        /// <summary>Decode a single image file to a Format32bppArgb bitmap, preserving its alpha channel. WebP
        /// goes through dwebp; everything else (PNG/JPEG) goes through WIC.</summary>
        public static Bitmap Decode(string path)
        {
            return Decode(path, long.MaxValue);
        }

        // N-tick-decode-pixel-budget-01: what the budget checks below let the self-test see. DwebpLaunches counts dwebp
        // processes started, PamPayloads counts PAMs whose payload was read past the header, WicDecodes counts WIC
        // images whose pixels were copied out: a candidate refused by its declared size is none of these.
        internal static int DwebpLaunches;
        internal static int PamPayloads;
        internal static int WicDecodes;
        // N-converter-duplicate-action-early-01: calls into a directory loader (ForDirectoryWithin, which ForDirectory
        // wraps), counted before the name is resolved or any file is touched, so a refusal that comes before loading shows
        // none at all, a header read included.
        internal static int LoaderEntries;

        /// <summary>As <see cref="Decode(string)"/>, refusing (<see cref="SpritePixelBudgetException"/>) an image whose
        /// declared size needs more than <paramref name="maximumPixels"/> BEFORE it is decoded: a WebP by its container
        /// header before dwebp starts, and again by dwebp's PAM header before the payload is buffered; any other image by
        /// the WIC frame's size before its pixels are copied (N-tick-decode-pixel-budget-01). A WebP whose container size
        /// cannot be read is held to the largest image dwebp can return before dwebp starts
        /// (N-tick-decode-predecode-residual-01 (4)).</summary>
        internal static Bitmap Decode(string path, long maximumPixels)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentNullException("path");
            if (path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                int declaredWidth, declaredHeight;
                bool sized = TryReadWebPSize(path, out declaredWidth, out declaredHeight);
                if (sized
                    && (long)declaredWidth * declaredHeight > maximumPixels)
                    throw new SpritePixelBudgetException(Path.GetFileName(path), (long)declaredWidth * declaredHeight, maximumPixels);
                // N-tick-decode-predecode-residual-01 (4): dwebp also decodes WebPs this reader does not size (a bare VP8L or
                // VP8 bitstream with no RIFF container, for one), and the PAM check below can only refuse one once dwebp is
                // running and its first bounded read may already hold pixels. With no declared size, the candidate is
                // admitted only while what is left covers the largest image dwebp can return, which the PAM reader bounds
                // at MaxPamSide a side; otherwise it is refused here, by name, and dwebp never starts for it.
                if (!sized && LargestDecodablePixels > maximumPixels)
                    throw SpritePixelBudgetException.Unsized(Path.GetFileName(path), LargestDecodablePixels, maximumPixels);
                int pamLength;
                byte[] pam = DwebpToPam(path, maximumPixels, out pamLength);
                return DecodePam(pam, pamLength, path);
            }
            using (FileStream fs = File.OpenRead(path))
                return DecodeStream(fs, maximumPixels, Path.GetFileName(path));
        }

        /// <summary>The canvas size a WebP's first chunk declares (VP8X, VP8L or a VP8 key frame), read from its first
        /// 30 bytes, or false when the file is not a WebP this can read; dwebp and the PAM check then decide.</summary>
        internal static bool TryReadWebPSize(string path, out int width, out int height)
        {
            width = 0;
            height = 0;
            var h = new byte[30];
            int length;
            using (FileStream fs = File.OpenRead(path)) length = fs.ReadAtLeast(h, h.Length, throwOnEndOfStream: false);
            if (length < 25 || h[0] != 'R' || h[1] != 'I' || h[2] != 'F' || h[3] != 'F'
                || h[8] != 'W' || h[9] != 'E' || h[10] != 'B' || h[11] != 'P' || h[12] != 'V' || h[13] != 'P' || h[14] != '8')
                return false;
            if (h[15] == 'L')
            {
                if (h[20] != 0x2F) return false;
                uint bits = (uint)(h[21] | h[22] << 8 | h[23] << 16 | h[24] << 24);
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return true;
            }
            if (length < 30) return false;
            if (h[15] == 'X')
            {
                width = (h[24] | h[25] << 8 | h[26] << 16) + 1;
                height = (h[27] | h[28] << 8 | h[29] << 16) + 1;
                return true;
            }
            if (h[15] == ' ' && h[23] == 0x9D && h[24] == 0x01 && h[25] == 0x2A)
            {
                width = (h[26] | h[27] << 8) & 0x3FFF;
                height = (h[28] | h[29] << 8) & 0x3FFF;
                return width > 0 && height > 0;
            }
            return false;
        }

        /// <summary>WIC-decode an image stream (straight BGRA) into a detached Format32bppArgb bitmap, refusing it by its
        /// frame's size, which WIC reads from the header, before any pixel is decoded.</summary>
        private static Bitmap DecodeStream(Stream source, long maximumPixels, string name)
        {
            // BitmapCacheOption.None, not OnLoad: OnLoad decodes the whole image inside Create, before its size can be
            // checked. The stream stays open (the caller's using) until CopyPixels below has read it.
            System.Windows.Media.Imaging.BitmapDecoder decoder =
                System.Windows.Media.Imaging.BitmapDecoder.Create(
                    source,
                    System.Windows.Media.Imaging.BitmapCreateOptions.None,
                    System.Windows.Media.Imaging.BitmapCacheOption.None);
            if (decoder.Frames == null || decoder.Frames.Count == 0)
                throw new InvalidOperationException("no frames decoded from the image stream");
            long declared = (long)decoder.Frames[0].PixelWidth * decoder.Frames[0].PixelHeight;
            if (declared > maximumPixels) throw new SpritePixelBudgetException(name, declared, maximumPixels);

            // Force straight BGRA (not premultiplied Pbgra32) so the bytes map 1:1 onto Format32bppArgb.
            System.Windows.Media.Imaging.FormatConvertedBitmap converted =
                new System.Windows.Media.Imaging.FormatConvertedBitmap(
                    decoder.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);

            System.Threading.Interlocked.Increment(ref WicDecodes);
            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = width * 4;
            byte[] pixels = new byte[height * stride];
            converted.CopyPixels(pixels, stride, 0);

            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(pixels, y * stride, IntPtr.Add(data.Scan0, y * data.Stride), stride);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        // The largest side this decoder will accept from a PAM header. libwebp itself caps a WebP at 16383
        // per side, so nothing real is refused; it exists to keep the allocation arithmetic honest against a
        // header that lies.
        private const int MaxPamSide = 16384;
        // The most pixels a PAM this decoder accepts can hold, so the most any WebP can cost the budget, whatever its
        // header says or fails to say (N-tick-decode-predecode-residual-01 (4)).
        internal const long LargestDecodablePixels = (long)MaxPamSide * MaxPamSide;
        // dwebp's header is under a hundred bytes; a header that has not ended by here is not dwebp's.
        internal const int MaxPamHeaderBytes = 1024;

        /// <summary>
        /// Turn dwebp's PAM into a Format32bppArgb bitmap. The header is seven ASCII lines --
        /// <c>P7</c>, <c>WIDTH w</c>, <c>HEIGHT h</c>, <c>DEPTH 4</c>, <c>MAXVAL 255</c>,
        /// <c>TUPLTYPE RGB_ALPHA</c>, <c>ENDHDR</c> -- followed by width*height*4 bytes of straight (not
        /// premultiplied) RGBA, top row first. GDI+ wants BGRA, so R and B swap on the way in. Anything but the
        /// 8-bit RGB_ALPHA shape is refused loudly rather than misread as pixels. <paramref name="pam"/> may be
        /// longer than the payload it holds (a stream's buffer), so every read is bounded by
        /// <paramref name="length"/>, never by the array (R-074).
        /// </summary>
        private static Bitmap DecodePam(byte[] pam, int length, string webpPath)
        {
            if (pam == null || length > pam.Length) throw new ArgumentException("PAM length exceeds its buffer", "length");
            if (length < 3 || pam[0] != (byte)'P' || pam[1] != (byte)'7')
                throw new InvalidOperationException("dwebp did not write a PAM (no P7 magic) for " + webpPath);

            int width = 0, height = 0, depth = 0, maxval = 0;
            string tupltype = null;
            int pos = 0;
            bool ended = false;
            while (pos < length && pos < MaxPamHeaderBytes)
            {
                int nl = Array.IndexOf(pam, (byte)'\n', pos, Math.Min(length, MaxPamHeaderBytes) - pos);
                if (nl < 0) break;
                string line = System.Text.Encoding.ASCII.GetString(pam, pos, nl - pos).Trim();
                pos = nl + 1;
                if (line.Length == 0 || line[0] == '#' || line == "P7") continue;
                if (line == "ENDHDR") { ended = true; break; }
                int space = line.IndexOf(' ');
                string key = space < 0 ? line : line.Substring(0, space);
                string value = space < 0 ? "" : line.Substring(space + 1).Trim();
                switch (key)
                {
                    case "WIDTH": width = HeaderInt(value, key, webpPath); break;
                    case "HEIGHT": height = HeaderInt(value, key, webpPath); break;
                    case "DEPTH": depth = HeaderInt(value, key, webpPath); break;
                    case "MAXVAL": maxval = HeaderInt(value, key, webpPath); break;
                    case "TUPLTYPE": tupltype = value; break;
                    default: break;   // a header key this decoder does not know is not a reason to refuse
                }
            }
            if (!ended)
                throw new InvalidOperationException("dwebp's PAM header for " + webpPath + " did not end within "
                    + MaxPamHeaderBytes + " bytes");
            if (depth != 4 || maxval != 255 || !string.Equals(tupltype, "RGB_ALPHA", StringComparison.Ordinal))
                throw new InvalidOperationException("dwebp wrote a PAM this decoder does not read for " + webpPath
                    + " (DEPTH " + depth + ", MAXVAL " + maxval + ", TUPLTYPE " + (tupltype ?? "(none)")
                    + "); 8-bit RGB_ALPHA is the only shape the alpha path accepts");
            if (width <= 0 || height <= 0 || width > MaxPamSide || height > MaxPamSide)
                throw new InvalidOperationException("dwebp's PAM for " + webpPath + " declares an impossible size "
                    + width + "x" + height);
            long expected = (long)width * height * 4;
            if ((long)length - pos < expected)
                throw new InvalidOperationException("dwebp's PAM payload for " + webpPath + " is short: "
                    + (length - pos) + " of " + expected + " bytes");

            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = width * 4;
                    var row = new byte[rowBytes];
                    for (int y = 0; y < height; y++)
                    {
                        int src = pos + y * rowBytes;
                        for (int x = 0; x < rowBytes; x += 4)
                        {
                            row[x + 0] = pam[src + x + 2];   // B <- R's slot
                            row[x + 1] = pam[src + x + 1];   // G
                            row[x + 2] = pam[src + x + 0];   // R <- B's slot
                            row[x + 3] = pam[src + x + 3];   // A, straight
                        }
                        Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }

        private static int HeaderInt(string value, string key, string webpPath)
        {
            int parsed;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                throw new InvalidOperationException("dwebp's PAM header for " + webpPath + " has a non-numeric "
                    + key + " (" + value + ")");
            return parsed;
        }

        /// <summary>Run the bundled dwebp on a .webp file and return the PAM bytes it streams to stdout. The
        /// array is the stream's own buffer and may be longer than the payload; <paramref name="length"/> is
        /// the payload. Handing the buffer over instead of ToArray() removes one whole copy of the raw RGBA
        /// (1 MiB for a 512px sprite, 256 MiB for an 8192px background) from the transient the decode holds
        /// before the bitmap exists (R-074). A property, not a measured saving.</summary>
        private static byte[] DwebpToPam(string webpPath, long maximumPixels, out int length)
        {
            string exe = FindDwebp();
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                // stdout carries the binary PAM, read raw via BaseStream; Latin1 is byte-preserving so the
                // (unused) text reader can never mangle a byte, and it satisfies the redirect-encoding invariant.
                StandardOutputEncoding = System.Text.Encoding.Latin1,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add(webpPath);
            psi.ArgumentList.Add("-quiet");
            psi.ArgumentList.Add("-pam");       // raw RGBA behind a text header: no PNG encode, no PNG decode
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("-");          // write it to stdout

            System.Threading.Interlocked.Increment(ref DwebpLaunches);
            using (Process p = Process.Start(psi))
            {
                // Drain stderr on another thread so a chatty decoder can never deadlock the stdout read.
                Task<string> err = p.StandardError.ReadToEndAsync();
                var outBytes = new MemoryStream();

                // BOUND THE READ, NOT ONLY THE WAIT. This was a synchronous CopyTo, which blocks until
                // stdout reaches EOF -- and for dwebp, EOF means the process exited. So the copy had to
                // finish before WaitForExit(30000) was reached at all, which put the timeout after the
                // only thing it could usefully bound. A dwebp that hung WITHOUT closing stdout hung the
                // converter permanently, and the 30 seconds this line exists for never applied to it.
                // The PAM is larger than the PNG was (four bytes a pixel, 1 MiB for a 512px sprite), and the
                // bound is unchanged: it is a wall-clock bound on a hung child, not a size.
                const int TimeoutMs = 30000;
                Task copy = CopyPamWithinAsync(p.StandardOutput.BaseStream, outBytes, maximumPixels, Path.GetFileName(webpPath));
                bool copied;
                try { copied = copy.Wait(TimeoutMs); }
                catch (AggregateException failed)
                {
                    // Refused by the PAM header's size, or the read failed: dwebp may still be writing, so it goes too.
                    try { p.Kill(true); } catch { }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed.GetBaseException()).Throw();
                    throw;
                }
                if (!copied)
                {
                    // Kill(true) takes the tree, matching Engine.cs. dwebp spawns nothing today, but a
                    // killed parent leaving a child holding the pipe is how this fix quietly comes undone.
                    try { p.Kill(true); } catch { }
                    throw new InvalidOperationException("dwebp timed out decoding " + webpPath);
                }
                // stdout is at EOF here, so the process is already finishing: this second bound covers
                // teardown, not work, which is why it is short rather than another 30 seconds.
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(true); } catch { }
                    throw new InvalidOperationException("dwebp timed out exiting after decoding " + webpPath);
                }
                if (p.ExitCode != 0)
                {
                    string detail = "";
                    try { detail = err.Result; } catch { }
                    throw new InvalidOperationException(
                        "dwebp failed (" + p.ExitCode + ") on " + webpPath + ": " + (detail ?? "").Trim());
                }
                if (outBytes.Length == 0)
                    throw new InvalidOperationException("dwebp produced no output for " + webpPath);
                ArraySegment<byte> segment;
                if (outBytes.TryGetBuffer(out segment) && segment.Offset == 0)
                {
                    length = segment.Count;
                    return segment.Array;
                }
                // A MemoryStream this method created is always exposable; the copy is the fallback the API
                // contract requires, not a path anything here reaches.
                byte[] pam = outBytes.ToArray();
                length = pam.Length;
                return pam;
            }
        }

        /// <summary>Copy dwebp's PAM from <paramref name="source"/> into <paramref name="target"/>, reading the header
        /// first in reads that never pass <see cref="MaxPamHeaderBytes"/> in all, and refusing
        /// (<see cref="SpritePixelBudgetException"/>) a PAM whose declared WIDTH x HEIGHT needs more than
        /// <paramref name="maximumPixels"/> while the buffer holds no more than that header bound: the payload is never
        /// buffered (N-tick-decode-pixel-budget-01). A header that does not end in that bound, or does not parse, is
        /// copied whole for <see cref="DecodePam"/> to refuse by its own rules, as before.</summary>
        internal static async Task CopyPamWithinAsync(Stream source, MemoryStream target, long maximumPixels, string name)
        {
            var buffer = new byte[81920];
            int read;
            while (target.Length < MaxPamHeaderBytes)
            {
                read = await source.ReadAsync(buffer, 0, MaxPamHeaderBytes - (int)target.Length).ConfigureAwait(false);
                if (read == 0) return;
                target.Write(buffer, 0, read);
                int width, height;
                int header = PamHeaderSize(target.GetBuffer(), (int)target.Length, out width, out height);
                if (header == 0) continue;
                if (header > 0 && (long)width * height > maximumPixels)
                    throw new SpritePixelBudgetException(name, (long)width * height, maximumPixels);
                break;
            }
            System.Threading.Interlocked.Increment(ref PamPayloads);
            while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                target.Write(buffer, 0, read);
        }

        /// <summary>1 with the WIDTH and HEIGHT a PAM header declares once its ENDHDR line is in the first
        /// <paramref name="length"/> bytes; 0 while it has not ended; -1 when it ended without a positive WIDTH and HEIGHT.</summary>
        private static int PamHeaderSize(byte[] pam, int length, out int width, out int height)
        {
            width = 0;
            height = 0;
            string text = System.Text.Encoding.ASCII.GetString(pam, 0, Math.Min(length, MaxPamHeaderBytes));
            int end = text.IndexOf("\nENDHDR", StringComparison.Ordinal);
            if (end < 0 || text.IndexOf('\n', end + 1) < 0) return 0;
            foreach (string raw in text.Substring(0, end).Split('\n'))
            {
                string line = raw.Trim();
                int space = line.IndexOf(' ');
                if (space < 0) continue;
                string key = line.Substring(0, space), value = line.Substring(space + 1).Trim();
                int parsed;
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) continue;
                if (key == "WIDTH") width = parsed;
                else if (key == "HEIGHT") height = parsed;
            }
            return width > 0 && height > 0 ? 1 : -1;
        }

        private static string _dwebpPath;

        /// <summary>Locate the bundled dwebp.exe beside the converter (output\native\dwebp.exe, or flat).</summary>
        private static string FindDwebp()
        {
            if (_dwebpPath != null) return _dwebpPath;
            var roots = new[]
            {
                AppContext.BaseDirectory,
                Path.GetDirectoryName(typeof(WebPLoader).Assembly.Location),
            };
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (string rel in new[] { Path.Combine("native", "dwebp.exe"), "dwebp.exe" })
                {
                    string candidate = Path.Combine(root, rel);
                    if (File.Exists(candidate)) { _dwebpPath = candidate; return candidate; }
                }
            }
            throw new FileNotFoundException(
                "dwebp.exe (the bundled WebP decoder) was not found next to the converter, so WebP sprites " +
                "cannot be decoded with their alpha channel. Expected it at native\\dwebp.exe.");
        }
    }
}
