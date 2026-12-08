using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace DesktopAICompanion.Tools.ShimejiConvert.Shimeji
{
    /// <summary>The composited sprite sheet plus the mapping every pose needs to find its tile.</summary>
    public sealed class SpriteSheet
    {
        public byte[] PngBytes;
        public string Base64Png;
        public int TilesX;
        public int TilesY;
        public int CellWidth;
        public int CellHeight;
        public double Scale;             // uniform scale applied to fit the caps/budget (1.0 = none)
        public bool IsAlpha;             // true = real alpha channel preserved (no magenta key); host renders per-pixel
        public int ProjectedXmlBytes;    // base64 length + a fixed markup allowance
        public readonly Dictionary<string, int> FrameIndexByKey =
            new Dictionary<string, int>(StringComparer.Ordinal); // ShimejiPose.FrameKey -> row-major tile index

        /// <summary>Ceiling (AnchorToTop) tiles whose sprite still had painted pixels below the bottom of the tile,
        /// by tile index, with how many painted rows the tile clip removed, in the sheet's own pixels. Filled by
        /// Compose (N-audit-1106-399), so the emitter's residue can name what the cell height cut off; empty for a
        /// sheet nothing was cut from.</summary>
        public readonly Dictionary<int, int> ClippedCeilingRows = new Dictionary<int, int>();

        /// <summary>The <see cref="FrameIndexByKey"/> key of the blank tile an image-less pose plays, which
        /// <see cref="SpriteSheetBuilder.Build"/> reserves when any pose it is given has no image. A real FrameKey
        /// always has anchor separators, so this cannot collide with authored art.</summary>
        public const string ImageLessFrameKey = "";
    }

    /// <summary>A sprite refused by its declared size BEFORE it was decoded, because it needs more pixels than the
    /// combined budget has left (N-tick-decode-pixel-budget-01).</summary>
    internal sealed class SpritePixelBudgetException : IOException
    {
        internal SpritePixelBudgetException(string sprite, long pixels, long remaining)
            : this("sprite '" + sprite + "' needs " + pixels + " pixels and the combined decoded sprite budget has " + remaining + " left, so it was not decoded",
                pixels, remaining, false)
        {
        }

        private SpritePixelBudgetException(string message, long pixels, long remaining, bool sizeUnread)
            : base(message)
        {
            Pixels = pixels;
            Remaining = remaining;
            SizeUnread = sizeUnread;
        }

        /// <summary>A sprite whose size could not be read before decoding, refused because the budget left is under
        /// <paramref name="mostPixels"/>, the most it could decode to (N-tick-decode-predecode-residual-01 (4)).</summary>
        internal static SpritePixelBudgetException Unsized(string sprite, long mostPixels, long remaining)
        {
            return new SpritePixelBudgetException("sprite '" + sprite + "' has no size that can be read before it is decoded, and the combined decoded sprite budget has "
                + remaining + " left, under the " + mostPixels + " pixels it could decode to, so it was not decoded", mostPixels, remaining, true);
        }

        /// <summary>The sprite's declared pixels, or for an <see cref="Unsized"/> refusal the most it could decode to.</summary>
        internal long Pixels { get; private set; }
        internal long Remaining { get; private set; }
        /// <summary>True for an <see cref="Unsized"/> refusal: <see cref="Pixels"/> is then a bound, not the sprite's size.</summary>
        internal bool SizeUnread { get; private set; }
    }

    /// <summary>
    /// Composites a Shimeji skin's individual pose PNGs into ONE equal-cell sprite sheet in the exact shape
    /// the desktopPet engine slices (Xml.ReadImages): tilesx * tilesy equal cells, row-major 0-based indices.
    /// In ALPHA mode, which every product caller uses (ShimejiEngine.ConvertSkin defaults to it, BundleConverter
    /// passes it, no CLI verb turns it off), the real alpha channel is preserved and the pet declares
    /// &lt;transparency&gt;Alpha, which the host renders per-pixel. Magenta KEY mode is the legacy path: only
    /// the DEV `composite` verb and the keyed self-tests build with it, and a keyed pet is what the host's
    /// colour-keying default (FormCompanion.Designer.cs) was written for. (This summary described the keyed
    /// path as the product's until F458.)
    ///
    /// Two things it must get right, both baked into pixels because animations.xml cannot express them:
    ///   * Anchor alignment. A Shimeji pose has an ImageAnchor hotspot (x,y) that stays fixed as frames change;
    ///     desktopPet has no per-frame anchor. So every frame is placed so its anchor lands at the SAME point
    ///     in the cell -- this bakes the x-offset the format's y-only &lt;offsety&gt; cannot carry.
    ///   * Transparency, in KEY mode only. Alpha is hard-thresholded onto magenta (below the cutoff -> keyed,
    ///     at/above -> opaque). A hard cutoff avoids the magenta halo a blend would leave; the cost is that
    ///     anti-aliased edges go jagged, which is why `composite` output looks rougher than what `convert`
    ///     ships. Genuinely-magenta art pixels are nudged to (254,0,255) so they are not keyed out.
    ///
    /// The caps are BOUND to CompanionXmlValidator's constants (cell size, tile count, sheet dimension and the
    /// XML budget, which is mostly this sheet's base64). It downscales uniformly to fit and fails loudly if it
    /// cannot.
    /// </summary>
    public static class SpriteSheetBuilder
    {
        public const int MaxCell = DesktopAICompanion.CompanionXmlValidator.MaximumSpriteFrameDimension;   // bound, not copied (F458)
        // A tick-clock member's cell cap, bound the same way (feature/shimeji-host-limits). TickPackEmitter reads it, and
        // never this builder's downscale: a tick member's geometry is the source's own pixels.
        public const int MaxTickCell = DesktopAICompanion.ShimejiFormatValidator.TickMaximumFrameDimension;
        // BOUND, not copied. This was a third literal 1024 tied to SpriteFrameStore.MaximumFrames by a
        // comment alone; the build-time assertion in ShimejiConvert.Engine.csproj reads only Xml.cs, so the
        // shim and this cap could each drift with nothing noticing (F462). CompanionXmlValidator.MaximumSpriteTiles
        // is itself bound to SpriteFrameStore.MaximumFrames at compile time -- the shim here in the engine, the
        // real class in PetStudio and the app, which source-link Xml.cs -- so every build agrees by
        // construction.
        public const int MaxTiles = DesktopAICompanion.CompanionXmlValidator.MaximumSpriteTiles;
        // How many distinct frames this will decode before the dedup pass tells it the real count. Four
        // times the cap: high enough that no real skin is refused by it, low enough that a malformed one
        // cannot make the converter decode unbounded bitmaps looking for a number it already exceeded.
        public const int MaxTilesBeforeDedup = MaxTiles * 4;
        // Count each distinct source image name once per Build, before collapsing byte-identical frames.
        // The largest skin in the measured corpus used 263,375,696 pixels on that basis. This cap leaves 14.7% headroom.
        internal const long MaximumDecodedFramePixels = 288L * 1024 * 1024;
        // 4096 x 4096 is exactly the validator's MaximumImagePixels (16 Mi), so a host that ever moves
        // MaximumImageDimension has to look at the pixel cap in the same change, or a square sheet at the new
        // side would pass this clamp and fail the validator on pixels (R-073's one remaining note). Build fits the two
        // sides only, so the compositor self-test asserts that a square at this side is inside the pixel cap
        // (N-bd-codex-converter-1-01); that assertion is the pixel control for every sheet this builder returns.
        public const int MaxSheetDimension = DesktopAICompanion.CompanionXmlValidator.MaximumImageDimension;
        // How far an ImageAnchor may lie OUTSIDE its own decoded frame, on any side, in source pixels
        // (N-studio-anchor-range-01). BOUND to the widest sheet the host accepts: an anchor further than that from its
        // frame makes the anchor-aligned cell wider or taller than any sheet the host takes from empty space alone, and
        // the fit below shrinks every frame to carry it (1000000000,8 drew every frame at one pixel and converted).
        // Measured 2026-12-07 over a private corpus of 2,850 actions files: of 534,667 poses, the 522,100 with usable
        // geometry (a readable PNG size) had a largest measured distance outside the frame of 404 px, and the repo's own
        // fixtures measured at most 5 px. Those are measured maxima for that sample, not bounds on what a skin may contain.
        // Relative to the frame, not absolute as the tick lowering's +-4096 is (TickPackEmitter.AddFrame): this path
        // admits sprites wider than 4096, and a bundle anchors each one at (width/2, height) of its own pixels.
        internal const int MaximumAnchorOutsideFrame = MaxSheetDimension;
        // Bound as well (F458). The validator's budget was raised from 4 MiB so a frame-heavy skin fills the sheet
        // up to the cell cap instead of being squeezed under it; whatever the validator says, this says.
        public const int XmlBudgetBytes = DesktopAICompanion.CompanionXmlValidator.MaximumXmlBytes;
        public const int MarkupAllowanceBytes = 256 * 1024;   // header/icon/animations markup + headroom
        public const int AlphaThreshold = 128;                // >= is opaque, < is keyed to magenta

        private const int MinCell = 8;                        // refuse to shrink a sheet into mush

        private static readonly int KeyB = 255, KeyG = 0, KeyR = 255; // magenta in RGB

        /// <summary>A loader that reads a pose image name (e.g. "/shime1.png") from a skin's img directory, and
        /// refuses one that resolves outside it.</summary>
        public static Func<string, Bitmap> FileLoader(string imgDir)
        {
            return FileLoader(imgDir, DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels);
        }

        internal static Func<string, Bitmap> FileLoader(string imgDir, long maximumPixels)
        {
            Func<string, long, Bitmap> load = FileLoaderWithin(imgDir, maximumPixels);
            return image => load(image, long.MaxValue);
        }

        /// <summary>As <see cref="FileLoader(string)"/>, for the compositor: told the pixels the combined budget has LEFT
        /// (<see cref="Build(IList{ShimejiPose}, Func{string, long, Bitmap}, bool, long, out SpriteSheet, out string)"/>), it
        /// refuses a sprite whose PNG header already needs more with <see cref="SpritePixelBudgetException"/> before decoding
        /// it, as the bundle route's <see cref="WebPLoader.ForDirectoryWithin"/> does (N-converter-classic-predecode-budget-01).
        /// ShimejiEngine.ConvertSkin hands this one to Build; the emitter's icon read keeps the plain loader.</summary>
        internal static Func<string, long, Bitmap> FileLoaderWithin(string imgDir)
        {
            return FileLoaderWithin(imgDir, DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels);
        }

        internal static Func<string, long, Bitmap> FileLoaderWithin(string imgDir, long maximumPixels)
        {
            return delegate(string image, long remaining)
            {
                string name = (image ?? "").TrimStart('/', '\\');
                // N-audit-1106-161: the name comes from the skin's actions.xml, and a plain join followed it
                // anywhere: "/../../x.png" climbed out of the img folder and "/C:/x.png" (its leading separator
                // trimmed) was rooted, so any local image could be read into the converted pet. Contained by its
                // resolved TEXT, as the tick path's SpriteRelative and the bundle path's WebPLoader.ContainedPath
                // contain theirs; unlike ContainedPath it does not refuse reparse points, because a classic skin
                // folder is often a synced one whose files are themselves reparse points (online-only files).
                string root = Path.GetFullPath(imgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string path = Path.GetFullPath(Path.Combine(root, name));
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Sprite '" + image + "' resolves outside the skin's img folder, so it is not read");
                if (!File.Exists(path)) throw new FileNotFoundException("Sprite not found: " + path);
                SourceSpriteReadForSelfTest?.Invoke("open", image);
                // GDI+ rejects valid long Windows filenames. Let FileStream open the validated path.
                using (var input = File.OpenRead(path))
                    return ReadSourceSprite(input, maximumPixels, image, remaining);
            };
        }

        /// <summary>Self-test seam, null in the product (N-converter-classic-predecode-budget-01): told each step of a source
        /// sprite read through <see cref="FileLoaderWithin(string, long)"/> or the plain loader built on it, in order, with the
        /// image name as the pose spells it: "open" when the file is opened, "header" once its first 24 bytes were read, and
        /// "decode" just before the decoder is handed the stream. A sprite refused by its header has an open and a header and
        /// no decode. Build adds "built" (image null) as it returns a sheet, so the reads before it are the compositor's.</summary>
        internal static Action<string, string> SourceSpriteReadForSelfTest;

        internal static Bitmap ReadSourceSprite(Stream input, long maximumPixels)
        {
            return ReadSourceSprite(input, maximumPixels, null, long.MaxValue);
        }

        /// <param name="sprite">The image name the refusal names, as the pose spells it.</param>
        /// <param name="remaining">What the compositor's combined budget has left: a sprite that needs more is refused with
        /// <see cref="SpritePixelBudgetException"/>, by its PNG header before it is decoded, or for another format by the
        /// decoder's dimensions before its pixels are copied. long.MaxValue for a read that has no combined budget.</param>
        internal static Bitmap ReadSourceSprite(Stream input, long maximumPixels, string sprite, long remaining)
        {
            var header = new byte[24];
            int length = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            input.Position = 0;
            SourceSpriteReadForSelfTest?.Invoke("header", sprite);
            if (length == header.Length)
                CheckPngSourceSize(header, maximumPixels);
            if (length == header.Length)
                CheckPngRemaining(header, sprite, remaining);

            // For other supported image formats, read the decoder's dimensions before forcing a pixel copy.
            SourceSpriteReadForSelfTest?.Invoke("decode", sprite);
            using (Image source = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false))
            {
                CheckSpritePixels(source.Width, source.Height, maximumPixels);
                CheckRemaining(sprite, source.Width, source.Height, remaining);
                return new Bitmap(source);
            }
        }

        private static void CheckPngRemaining(byte[] header, string sprite, long remaining)
        {
            int width, height;
            if (DesktopAICompanion.CompanionXmlValidator.TryReadPngDimensions(header, out width, out height))
                CheckRemaining(sprite, width, height, remaining);
        }

        /// <summary>The combined budget's pre-decode check (N-converter-classic-predecode-budget-01): a sprite that needs no
        /// more than what is left is admitted, so a set of sprites exactly filling the budget converts.</summary>
        private static void CheckRemaining(string sprite, int width, int height, long remaining)
        {
            long pixels = (long)width * height;
            if (pixels > remaining) throw new SpritePixelBudgetException(sprite, pixels, remaining);
        }

        internal static void CheckPngSourceSize(byte[] header, long maximumPixels)
        {
            int width, height;
            if (DesktopAICompanion.CompanionXmlValidator.TryReadPngDimensions(header, out width, out height))
                CheckSpritePixels(width, height, maximumPixels);
        }

        private static void CheckSpritePixels(int width, int height, long maximumPixels)
        {
            if ((long)width * height > maximumPixels)
                throw new InvalidDataException("The sprite is " + width + "x" + height + " pixels. The source image limit is " + maximumPixels + " pixels.");
        }

        /// <summary>How many decoded bitmaps the last <see cref="Build"/> still held when it began composing:
        /// the peak the compose loop works against. Exposed for the compositor self-test, which is the only
        /// way to see that byte-identical duplicates were released before the sheet was drawn (RA-389).</summary>
        internal static int LastComposeBitmapCount;

        /// <summary>
        /// Composite <paramref name="poses"/> into one equal-cell sheet, loading each distinct image name once
        /// through <paramref name="load"/>. True with the sheet, false with <paramref name="error"/> set.
        /// </summary>
        /// <param name="poses">
        /// The poses to draw, and an OUTPUT as well as an input: every pose whose
        /// <see cref="ShimejiPose.AnchorFollowsSprite"/> is set is rewritten IN PLACE to the anchor of its
        /// decoded bitmap, (Width/2, Height), before this returns -- on failure too, since the rewrite precedes
        /// the caps. That is the contract, not a side effect to tidy away: <see cref="ShimejiPose.FrameKey"/>
        /// carries the anchor, the emitter looks its frames up by that key afterwards, and BundleConverter
        /// reads the same objects after Build to name the sprites that disagreed with their manifest. Callers
        /// pass the config's own pose instances for exactly that reason (RA-390; the mechanism is F444's).
        /// </param>
        /// <param name="load">Image name (as the pose spells it) to a bitmap this method will own and dispose.</param>
        /// <param name="alpha">True keeps the real alpha channel; false keys transparency to magenta.</param>
        public static bool Build(IList<ShimejiPose> poses, Func<string, Bitmap> load, bool alpha,
            out SpriteSheet sheet, out string error)
        {
            return Build(poses, load, alpha, MaximumDecodedFramePixels, out sheet, out error);
        }

        internal static bool Build(IList<ShimejiPose> poses, Func<string, Bitmap> load, bool alpha,
            long maximumDecodedFramePixels, out SpriteSheet sheet, out string error)
        {
            return Build(poses, (image, remaining) => load(image), alpha, maximumDecodedFramePixels, out sheet, out error);
        }

        /// <summary>As <see cref="Build(IList{ShimejiPose}, Func{string, Bitmap}, bool, out SpriteSheet, out string)"/>,
        /// with a loader told the pixels the combined budget has LEFT before it decodes each distinct image
        /// (N-tick-decode-pixel-budget-01). A loader that can read the image's size before decoding it throws
        /// <see cref="SpritePixelBudgetException"/> when the image needs more, and the candidate is never decoded; the
        /// bundle path's <see cref="WebPLoader.ForDirectoryWithin"/> does. The count after each load below stays the
        /// truth for a loader that cannot.</summary>
        internal static bool Build(IList<ShimejiPose> poses, Func<string, long, Bitmap> loadWithin, bool alpha,
            out SpriteSheet sheet, out string error)
        {
            return Build(poses, loadWithin, alpha, MaximumDecodedFramePixels, out sheet, out error);
        }

        internal static bool Build(IList<ShimejiPose> poses, Func<string, long, Bitmap> loadWithin, bool alpha,
            long maximumDecodedFramePixels, out SpriteSheet sheet, out string error)
        {
            sheet = null;
            error = null;

            // 1. distinct frames by (image, anchor), first-seen order.
            //
            //    An image-less pose draws nothing, but its slot still needs a frame index (a classic frame index
            //    cannot be -1), so it RESERVES one blank tile here, before the tile cap, the grid and the scale
            //    are chosen below (N-bd-codex-converter-1-01). The emitter used to append that tile to the
            //    finished sheet: a grid this method had filled exactly grew a whole row after the fit, so a sheet
            //    fitted to the 4096 px cap (16 rows of 256 px cells) was refused on the very size it had been
            //    fitted to, and one fitted to the XML budget was re-encoded past it. Counted once however many
            //    image-less poses there are: every one of them plays the same blank picture.
            var frames = new List<ShimejiPose>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int blankTiles = 0;
            foreach (ShimejiPose p in poses)
            {
                if (p == null) continue;
                if (string.IsNullOrEmpty(p.Image)) { blankTiles = 1; continue; }
                if (seen.Add(p.FrameKey)) frames.Add(p);
            }
            if (frames.Count == 0) { error = "the skin has no sprite poses to composite."; return false; }
            // NOT the tile cap. That is applied AFTER the byte-identical collapse below, because the collapse
            // routinely removes hundreds of cells and testing the cap first rejected skins that would have
            // fit comfortably -- the Android-Shimeji templates the dedup comment names are exactly that
            // shape, roughly 1100 distinct FrameKeys collapsing to about 600. This is only a bound on how
            // much this method will LOAD before it knows the real number, so a malformed skin cannot make it
            // decode unbounded bitmaps. Generous by design: no plausible skin sits between these two limits.
            if (frames.Count > MaxTilesBeforeDedup)
            {
                error = string.Format(
                    "{0} distinct frames is more than this converter will even load ({1}); the tile limit is {2}.",
                    frames.Count, MaxTilesBeforeDedup, MaxTiles);
                return false;
            }

            // 2. load images once, keyed by name.
            var images = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
            long retainedPixels = 0;
            try
            {
                foreach (ShimejiPose f in frames)
                {
                    if (images.ContainsKey(f.Image)) continue;
                    Bitmap bmp;
                    try { bmp = loadWithin(f.Image, maximumDecodedFramePixels - retainedPixels); }
                    catch (SpritePixelBudgetException over) when (over.SizeUnread)
                    {
                        // N-tick-decode-predecode-residual-01 (4): no size could be read, so the sprite is named with the bound it
                        // was held to rather than a size it may not have.
                        error = "sprite '" + f.Image + "' has no size that can be read before it is decoded, and the combined decoded sprite limit of " +
                            maximumDecodedFramePixels + " pixels has " + over.Remaining + " left (" + retainedPixels + " already loaded), under the " +
                            over.Pixels + " pixels it could decode to, so it was not decoded.";
                        return false;
                    }
                    catch (SpritePixelBudgetException over)
                    {
                        // Refused by its size before it was decoded: the same refusal the count below gives a decoded one.
                        error = "sprite '" + f.Image + "' would exceed the combined decoded sprite limit of " +
                            maximumDecodedFramePixels + " pixels (" + retainedPixels + " already loaded, " + over.Pixels + " in this sprite).";
                        return false;
                    }
                    catch (Exception ex) { error = "could not load sprite '" + f.Image + "': " + ex.Message; return false; }
                    if (bmp == null) { error = "sprite loader returned null for '" + f.Image + "'."; return false; }
                    images[f.Image] = bmp; // owned by the finally below, including on a budget refusal
                    long pixels = (long)bmp.Width * bmp.Height;
                    if (pixels > maximumDecodedFramePixels - retainedPixels)
                    {
                        error = "sprite '" + f.Image + "' would exceed the combined decoded sprite limit of " +
                            maximumDecodedFramePixels + " pixels (" + retainedPixels + " already loaded, " + pixels + " in this sprite).";
                        return false;
                    }
                    retainedPixels += pixels;
                }

                // 2a. RE-ANCHOR the poses whose anchor was derived, not authored, from the bitmaps just decoded.
                //
                // A bundle pose's anchor is (width/2, height) of the manifest's declared sprites.size, and the
                // cell's HEIGHT below is max(AnchorY) while its width comes from the real bitmap -- so a sprite
                // shorter than declared was drawn at the cell top with an empty band under its feet (it floats
                // by the difference), and one taller than declared lost its bottom rows to the tile clip. The
                // validator, the graph and the round-trip cannot see either, and the pet is ACCEPTED. Measured
                // over 948 real bundles: 5 disagree with their own manifest (Finn and Goob at 768 with six
                // 512px frames, Ryomen Sukuna declared 512 with a 1024px sprite, Wemmbu at 4096 with 4608-,
                // 3632- and 1008-row sprites, mafioso 511 wide), none of them shipped (F444). Bundles anchor
                // bottom-centre BY DEFINITION, so per-frame re-anchoring to the pixels is the right answer for
                // a mixed-size bundle, not a compromise.
                //
                // EVERY pose in the input, not only the deduplicated `frames`: FrameKey carries the anchor,
                // and step 1 dropped the later poses that shared a key. The emitter looks each pose up by its
                // own FrameKey afterwards, so a pose left on the declared anchor would miss the tile and its
                // animation would silently lose the frame. All poses sharing an image get the same new anchor,
                // so the step-1 grouping is unchanged. Placed before 2b, whose content key also reads the anchor.
                foreach (ShimejiPose p in poses)
                {
                    if (p == null || !p.AnchorFollowsSprite || string.IsNullOrEmpty(p.Image)) continue;
                    Bitmap real;
                    if (!images.TryGetValue(p.Image, out real)) continue;
                    p.AnchorX = real.Width / 2;
                    p.AnchorY = real.Height;
                }

                // 2b. collapse frames whose CELL would be byte-identical.
                //
                // Step 1 deduped by FrameKey, which is the image NAME plus the anchor -- so a skin that
                // ships the same picture under two filenames got two cells. Both causes are real: an
                // Android-Shimeji template that duplicates sprite files, and a reversed sequence (one skin's
                // `descend` is its `climb` frame-for-frame backwards) which needs no new cells at all,
                // because <sequence> already takes an arbitrary frame list. Across the 31 shipped converted
                // pets that was 559 wasted cells and 20% of their XML.
                //
                // What makes two cells identical is the source PIXELS plus everything that decides where
                // they land in the cell: the anchor, and whether the pose hangs from the cell top. Scale is
                // uniform across the sheet, so it cannot separate two otherwise-identical frames.
                var aliasToOwnerKey = new Dictionary<string, string>(StringComparer.Ordinal);
                {
                    var ownerByContent = new Dictionary<string, string>(StringComparer.Ordinal);
                    var deduped = new List<ShimejiPose>(frames.Count);
                    var imageHash = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (ShimejiPose f in frames)
                    {
                        string ih;
                        if (!imageHash.TryGetValue(f.Image, out ih))
                        {
                            ih = BitmapContentHash(images[f.Image]);
                            imageHash[f.Image] = ih;
                        }
                        string content = ih + "|" + f.AnchorX + "," + f.AnchorY + "," + (f.AnchorToTop ? 1 : 0);
                        string ownerKey;
                        if (ownerByContent.TryGetValue(content, out ownerKey))
                        {
                            aliasToOwnerKey[f.FrameKey] = ownerKey;   // same picture, same placement
                            continue;
                        }
                        ownerByContent[content] = f.FrameKey;
                        deduped.Add(f);
                    }
                    frames = deduped;
                }

                // Release the bitmaps no surviving frame draws from. Step 2 decoded one 32bppArgb bitmap per
                // distinct image NAME and the finally below disposed them all at the end, so every duplicate
                // that 2b collapsed stayed resident through step 3 and every Compose iteration: for the
                // ~1100-name Android-template shape the dedup comment cites, at 1 MiB per 512px sprite, about
                // twice the memory the ~600 survivors need, held for the whole conversion inside the host
                // process when Pet Studio imports (RA-389). Compose reads images[f.Image] for the survivors
                // only, and a name can survive under one anchor while its other FrameKey was collapsed, so the
                // test is on the NAME set the survivors reference, not on which FrameKeys were aliased. A
                // property (the peak is distinct pixels, not distinct names), asserted by the compositor
                // self-test through LastComposeBitmapCount; no memory figure is claimed.
                {
                    var referenced = new HashSet<string>(StringComparer.Ordinal);
                    foreach (ShimejiPose f in frames) referenced.Add(f.Image);
                    var unreferenced = new List<string>();
                    foreach (string name in images.Keys)
                        if (!referenced.Contains(name)) unreferenced.Add(name);
                    foreach (string name in unreferenced)
                    {
                        images[name].Dispose();
                        images.Remove(name);
                    }
                    LastComposeBitmapCount = images.Count;
                }

                // NOW the tile cap, on what the sheet will actually carry: the reserved blank tile included.
                if (frames.Count + blankTiles > MaxTiles)
                {
                    error = string.Format(
                        "{0} distinct frames{1} exceeds the {2}-tile limit (after collapsing byte-identical cells).",
                        frames.Count, blankTiles > 0 ? " plus the blank tile an image-less pose needs" : "", MaxTiles);
                    return false;
                }

                // 3. anchor-aligned unscaled cell size. Every frame's anchor maps to O=(Ox,Oy); the cell must
                //    hold the widest left/right extents any frame has around its anchor.
                //
                //    VERTICALLY the anchor is put on the cell's BOTTOM EDGE, not somewhere inside it. The
                //    Shimeji ImageAnchor is the mascot's ground-contact point, and the host stands a pet by
                //    putting its WINDOW's bottom edge on the floor -- and the window is one cell. Reserving
                //    `below` pixels underneath the anchor therefore lifted every pet off the ground by that
                //    much: Hornet's standing frame sat 14px clear of the taskbar while a hand-authored sheep
                //    (whose tight cell has no such gap) stood on it correctly. Anything a source frame draws
                //    BELOW its own anchor is below the floor line, so dropping it is also what the original
                //    means. Reclaiming that band makes the sheet smaller too.
                int ox = 0, oy = 0, minY = 0;
                long right = 0;
                // The frame whose anchor lies farthest outside its own pixels, which both refusals below name.
                ShimejiPose farthest = null;
                long farthestOutside = 0;
                foreach (ShimejiPose f in frames)
                {
                    Bitmap b = images[f.Image];
                    ox = Math.Max(ox, f.AnchorX);
                    right = Math.Max(right, (long)b.Width - f.AnchorX);
                    oy = Math.Max(oy, f.AnchorY);
                    minY = Math.Min(minY, f.AnchorY);
                    long outside = AnchorOutsideFrame(f.AnchorX, f.AnchorY, b.Width, b.Height);
                    if (outside > farthestOutside) { farthestOutside = outside; farthest = f; }
                }
                // Overflow first (F-C48): only an anchor far past the range below can overflow, so the pose it names
                // is the one that did.
                if (ox + right > int.MaxValue || (long)oy - minY > int.MaxValue)
                {
                    error = "ImageAnchor extents exceed the supported coordinate range ("
                        + (farthest == null ? "no pose named" : "sprite '" + farthest.Image + "', ImageAnchor " + farthest.AnchorX + "," + farthest.AnchorY) + ").";
                    return false;
                }
                // N-studio-anchor-range-01: in int range but further outside its frame than MaximumAnchorOutsideFrame.
                if (farthestOutside > MaximumAnchorOutsideFrame)
                {
                    Bitmap fb = images[farthest.Image];
                    error = "sprite '" + farthest.Image + "' has ImageAnchor " + farthest.AnchorX + "," + farthest.AnchorY + ", "
                        + farthestOutside + " px outside its " + fb.Width + "x" + fb.Height + " frame. An anchor may lie at most "
                        + MaximumAnchorOutsideFrame + " px outside its frame; past that the cell is mostly empty space and every frame shrinks to fit it.";
                    return false;
                }
                int cellW = Math.Max(1, (int)(ox + right));
                int cellH = Math.Max(1, oy);

                int n = frames.Count;
                // The reserved blank tile is the one after the last drawn frame. Compose clears the whole sheet to
                // the background (transparent, or the magenta key) and clips every frame to its own tile, so that
                // tile stays background. The grid, the sheet clamp and the budget loop below all see it.
                int tiles = n + blankTiles;
                int tilesX = (int)Math.Ceiling(Math.Sqrt(tiles));
                int tilesY = (int)Math.Ceiling((double)tiles / tilesX);

                // initial scale: satisfy the 256 px cell cap and the 4096 px sheet cap.
                double scale = Math.Min(1.0, Math.Min((double)MaxCell / cellW, (double)MaxCell / cellH));
                scale = ClampSheet(scale, cellW, cellH, tilesX, tilesY);

                // 4. compose, encode, and shrink until the base64 fits the XML budget.
                for (int iteration = 0; iteration < 8; iteration++)
                {
                    int scaledCellW = Math.Max(1, (int)Math.Round(cellW * scale));
                    int scaledCellH = Math.Max(1, (int)Math.Round(cellH * scale));

                    // ROUNDING CAN LAND THE SHEET ON THE FAR SIDE OF THE CAP. After a binding clamp, cell*scale
                    // is exactly 4096/tiles, and Math.Round takes the .5-and-up half of those UP: for tilesX in
                    // {17, 18, 19, 20, 24, 25, 26, 27, 30} the sheet came out 4097-4110 px wide and the app's
                    // validator refused it ("invalid dimensions or tile geometry") -- a convertible skin,
                    // refused, with the compositor reporting success (F459). Re-fit the SCALE rather than
                    // trimming the cell: Compose scales sprites by `scale`, so a trimmed cell would clip the
                    // tallest frame's anchor row, while a fractionally smaller scale keeps every frame whole and
                    // inside the tile. Integer division floors the target cell, so tiles * cell <= the cap by
                    // construction. Nearest rounding is kept for every other sheet, deliberately: switching to
                    // Floor would shave a pixel off every fractional-scale pet on re-conversion (six shipped
                    // sit below scale 1), which is download churn for no defect.
                    if (tilesX * scaledCellW > MaxSheetDimension || tilesY * scaledCellH > MaxSheetDimension)
                    {
                        double fitW = (double)(MaxSheetDimension / tilesX) / cellW;
                        double fitH = (double)(MaxSheetDimension / tilesY) / cellH;
                        scale = Math.Min(scale, Math.Min(fitW, fitH));
                        scaledCellW = Math.Max(1, (int)Math.Round(cellW * scale));
                        scaledCellH = Math.Max(1, (int)Math.Round(cellH * scale));
                    }

                    SpriteSheet built = Compose(frames, images, ox, oy, scale, scaledCellW, scaledCellH, tilesX, tilesY, alpha);
                    int projected = built.Base64Png.Length + MarkupAllowanceBytes;
                    if (projected <= XmlBudgetBytes)
                    {
                        // Every pose that was collapsed in 2b still has to resolve to a tile, or the caller
                        // would look up its FrameKey, miss, and emit an animation with no frames.
                        foreach (var alias in aliasToOwnerKey)
                        {
                            int owner;
                            if (built.FrameIndexByKey.TryGetValue(alias.Value, out owner))
                                built.FrameIndexByKey[alias.Key] = owner;
                        }
                        // The encoding just measured already holds the blank tile, so the emitter plays it as it is.
                        if (blankTiles > 0) built.FrameIndexByKey[SpriteSheet.ImageLessFrameKey] = n;
                        built.ProjectedXmlBytes = projected;
                        sheet = built;
                        // The compositor's reads end here: a self-test tells them from a caller's later reads (the
                        // emitter's icon) by this mark, whichever loader the caller handed Build.
                        SourceSpriteReadForSelfTest?.Invoke("built", null);
                        return true;
                    }
                    if (scaledCellW <= MinCell || scaledCellH <= MinCell)
                    {
                        error = string.Format(
                            "skin is too large: {0} frames project to {1:N0} bytes of XML, over the {2:N0} limit, " +
                            "even at the minimum cell size. Reduce the sprite count or resolution.",
                            n, projected, XmlBudgetBytes);
                        return false;
                    }
                    scale *= 0.85;
                }
                error = "could not fit the sheet within the XML budget after downscaling.";
                return false;
            }
            finally
            {
                foreach (Bitmap b in images.Values) b.Dispose();
            }
        }

        /// <summary>How many pixels an anchor lies outside its frame's own box, [0, width] by [0, height]: 0 inside it,
        /// otherwise the larger of the two axes' distances. In long, so no int anchor can wrap it.</summary>
        internal static long AnchorOutsideFrame(int anchorX, int anchorY, int width, int height)
        {
            long x = Math.Max(Math.Max(0L, -(long)anchorX), (long)anchorX - width);
            long y = Math.Max(Math.Max(0L, -(long)anchorY), (long)anchorY - height);
            return Math.Max(x, y);
        }

        /// <summary>
        /// Shrink <paramref name="scale"/> just enough that neither sheet side exceeds <see cref="MaxSheetDimension"/>:
        /// the SMALLER of the two ratios, applied once.
        ///
        /// The first version multiplied both ratios in, one after the other, with the height ratio computed
        /// from the pre-clamp size and then applied to a scale the width ratio had already reduced. When both
        /// sides were over the cap the factor was their PRODUCT: the ~600-cell 512px Android-template shape the
        /// dedup comment names (tiles 25x24, cell-cap scale 0.5, ratios 0.64 and 0.667) came out at 0.2133 --
        /// 109px cells on a 2725x2616 sheet -- where 0.32 gives 163px cells inside every cap. The host renders
        /// a frame at sheet width / tilesx, so that was the pet at two thirds of the size the caps allow,
        /// silently, on the very shape the XmlBudgetBytes comment says the budget was raised to fill (F459).
        /// Internal so the self-test can assert the arithmetic over a grid of shapes without a 4096px fixture.
        /// </summary>
        internal static double ClampSheet(double scale, int cellW, int cellH, int tilesX, int tilesY)
        {
            double sheetW = (double)tilesX * cellW * scale;
            double sheetH = (double)tilesY * cellH * scale;
            double factor = 1.0;
            if (sheetW > MaxSheetDimension) factor = Math.Min(factor, MaxSheetDimension / sheetW);
            if (sheetH > MaxSheetDimension) factor = Math.Min(factor, MaxSheetDimension / sheetH);
            return scale * factor;
        }

        private static SpriteSheet Compose(List<ShimejiPose> frames, Dictionary<string, Bitmap> images,
            int ox, int oy, double scale, int scaledCellW, int scaledCellH, int tilesX, int tilesY, bool alpha)
        {
            var result = new SpriteSheet
            {
                TilesX = tilesX,
                TilesY = tilesY,
                CellWidth = scaledCellW,
                CellHeight = scaledCellH,
                Scale = scale,
                IsAlpha = alpha,
            };

            int sheetW = tilesX * scaledCellW;
            int sheetH = tilesY * scaledCellH;

            using (var sheet = new Bitmap(sheetW, sheetH, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(sheet))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(alpha
                        ? Color.FromArgb(0, 0, 0, 0)                  // transparent background (real alpha preserved)
                        : Color.FromArgb(255, KeyR, KeyG, KeyB));     // magenta background = the transparency key
                }

                for (int i = 0; i < frames.Count; i++)
                {
                    ShimejiPose f = frames[i];
                    Bitmap src = images[f.Image];
                    int col = i % tilesX;
                    int row = i / tilesX;
                    result.FrameIndexByKey[f.FrameKey] = i;

                    int sw = Math.Max(1, (int)Math.Round(src.Width * scale));
                    int sh = Math.Max(1, (int)Math.Round(src.Height * scale));

                    using (var scaled = new Bitmap(sw, sh, PixelFormat.Format32bppArgb))
                    {
                        using (var g = Graphics.FromImage(scaled))
                        {
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.Clear(Color.FromArgb(0, 0, 0, 0));
                            g.DrawImage(src, new Rectangle(0, 0, sw, sh));
                        }
                        if (!alpha) KeyToMagenta(scaled);            // alpha mode keeps the sprite's real anti-aliased edges

                        int offsetX = (int)Math.Round((ox - f.AnchorX) * scale);
                        int offsetY;
                        int srcY;
                        if (f.AnchorToTop)
                        {
                            // Ceiling pose: the contact point goes on the cell's TOP edge, because the engine
                            // pins the window's TOP to the screen top at a horizontal border.
                            //
                            // Where that contact point IS depends on the source. A desktop Shimeji ceiling
                            // pose anchors at 64,48 -- near the top, because that is where the mascot grips --
                            // so the 48px above it is inside the ceiling and gets skipped. An Android bundle
                            // anchors EVERY pose bottom-centre, so its "anchor" is the sprite's bottom edge and
                            // carries no ceiling meaning at all; skipping AnchorY rows there skipped the whole
                            // image and emitted a blank tile (shipped in 1.9.4 and caught on Kopo).
                            //
                            // So only treat the anchor as a ceiling contact point when it actually sits in the
                            // top half. Otherwise align the sprite's own top to the cell top and skip nothing.
                            offsetY = 0;
                            int anchorFromTop = (int)Math.Round(f.AnchorY * scale);
                            srcY = (f.AnchorY <= src.Height / 2) ? Math.Max(0, anchorFromTop) : 0;
                            // Belt and braces: whatever the arithmetic, never skip so far that the tile comes
                            // out empty. A blank tile is invisible at conversion time and only shows up as a
                            // pet that vanishes mid-animation.
                            if (srcY >= sh) srcY = 0;

                            // The cell's height is the largest anchor height, which the floor poses set (step 3),
                            // and a ceiling pose hangs DOWN
                            // from the cell top, so one that reaches further below its grip than that height loses
                            // its lowest rows to the tile clip below, with nothing saying so (N-audit-1106-399). The
                            // reference conf's ceiling poses span 80 of the 128 rows its floor poses need, but
                            // nothing holds another skin to that. Measured here and named in the residue rather than
                            // fixed in pixels: a taller cell is a taller window for every pose (the host stands a pet
                            // on its window's bottom edge and enters the ceiling when the window's top reaches the
                            // screen top), and shrinking only these frames would draw the pet at two sizes. Only
                            // PAINTED rows count, so a sprite padded with transparent rows below its art is not
                            // reported for losing nothing.
                            if (sh - srcY > scaledCellH)
                            {
                                int lost = LowestPaintedRow(scaled, alpha) + 1 - (srcY + scaledCellH);
                                if (lost > 0) result.ClippedCeilingRows[i] = lost;
                            }
                        }
                        else
                        {
                            offsetY = (int)Math.Round((oy - f.AnchorY) * scale);
                            if (offsetY >= scaledCellH) continue;
                            srcY = 0;
                        }
                        int placeX = col * scaledCellW + offsetX;
                        int placeY = row * scaledCellH + offsetY;
                        // Room left inside THIS tile. The cell now ends at the anchor, so a frame with pixels
                        // below its own anchor is taller than its tile and must be clipped, or it bleeds into
                        // the neighbouring frame.
                        BlitOpaque(sheet, scaled, placeX, placeY, scaledCellW - offsetX, scaledCellH - offsetY, 0, srcY);
                    }
                }

                using (var ms = new MemoryStream())
                {
                    sheet.Save(ms, ImageFormat.Png);
                    result.PngBytes = ms.ToArray();
                }
            }
            result.Base64Png = Convert.ToBase64String(result.PngBytes);
            return result;
        }

        /// <summary>SHA-256 of a bitmap's pixels, read row by row through a fixed 32bppArgb view so neither
        /// stride padding nor the source's own pixel format can make two identical pictures hash apart.</summary>
        private static string BitmapContentHash(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[bmp.Width * 4];
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    // Dimensions go in first: two bitmaps can otherwise agree on every row they share.
                    byte[] dims = System.Text.Encoding.ASCII.GetBytes(bmp.Width + "x" + bmp.Height + ":");
                    sha.TransformBlock(dims, 0, dims.Length, null, 0);
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(
                            data.Scan0 + y * data.Stride, row, 0, row.Length);
                        sha.TransformBlock(row, 0, row.Length, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    return BitConverter.ToString(sha.Hash);
                }
            }
            finally { bmp.UnlockBits(data); }
        }

        /// <summary>The index of the lowest row of <paramref name="bmp"/> (a Format32bppArgb sprite as Compose blits it)
        /// that carries a painted pixel, or -1 for none. Painted is what the sheet shows: any alpha in alpha mode, and
        /// anything but the magenta key in key mode, where KeyToMagenta has already made every pixel opaque.</summary>
        private static int LowestPaintedRow(Bitmap bmp, bool alpha)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[bmp.Width * 4];
                for (int y = bmp.Height - 1; y >= 0; y--)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    for (int i = 0; i < row.Length; i += 4) // BGRA
                    {
                        bool painted = alpha
                            ? row[i + 3] != 0
                            : !(row[i + 0] == KeyB && row[i + 1] == KeyG && row[i + 2] == KeyR);
                        if (painted) return y;
                    }
                }
                return -1;
            }
            finally { bmp.UnlockBits(data); }
        }

        // Hard-threshold alpha onto magenta, in place, on a Format32bppArgb bitmap.
        private static void KeyToMagenta(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int bytes = Math.Abs(data.Stride) * bmp.Height;
                var buf = new byte[bytes];
                Marshal.Copy(data.Scan0, buf, 0, bytes);
                for (int y = 0; y < bmp.Height; y++)
                {
                    int rowStart = y * data.Stride;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        int i = rowStart + x * 4; // BGRA
                        byte a = buf[i + 3];
                        if (a < AlphaThreshold)
                        {
                            buf[i + 0] = (byte)KeyB; buf[i + 1] = (byte)KeyG; buf[i + 2] = (byte)KeyR; buf[i + 3] = 255;
                        }
                        else
                        {
                            // opaque; avoid a genuine magenta art pixel being keyed out.
                            if (buf[i + 0] == 255 && buf[i + 1] == 0 && buf[i + 2] == 255) buf[i + 2] = 254;
                            buf[i + 3] = 255;
                        }
                    }
                }
                Marshal.Copy(buf, 0, data.Scan0, bytes);
            }
            finally { bmp.UnlockBits(data); }
        }

        // Copy every pixel of an opaque source onto the sheet at (dx,dy), clipped to the sheet bounds.
        /// <summary>
        /// Draw one frame into its tile, CLIPPED to that tile.
        ///
        /// The clip is not defensive tidiness, it is required. Now that the cell ends at the anchor rather
        /// than reserving a band beneath it, a frame with pixels below its own anchor is taller than its tile
        /// and would spill into the neighbouring one -- which is exactly what happened: a black blob from the
        /// frame above appeared in the corner of Hornet's drag frame. Clipping keeps the overflow (which is
        /// below the floor line anyway) out of the sheet.
        /// </summary>
        /// <param name="roomW">Pixels left in the tile to the right of dx.</param>
        /// <param name="roomH">Pixels left in the tile below dy.</param>
        /// <param name="srcX">Skip this much of the SOURCE horizontally.</param>
        /// <param name="srcY">Skip this much of the SOURCE vertically. This is how a top-anchored
        /// (ceiling) frame drops the band above its anchor instead of drawing it up into the
        /// neighbouring tile.</param>
        private static void BlitOpaque(Bitmap sheet, Bitmap src, int dx, int dy, int roomW, int roomH, int srcX, int srcY)
        {
            if (srcX < 0) srcX = 0;
            if (srcY < 0) srcY = 0;
            int clipW = Math.Min(src.Width - srcX, roomW);
            int clipH = Math.Min(src.Height - srcY, roomH);
            if (clipW <= 0 || clipH <= 0) return;

            using (var g = Graphics.FromImage(sheet))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(src, new Rectangle(dx, dy, clipW, clipH),
                    srcX, srcY, clipW, clipH, GraphicsUnit.Pixel);
            }
        }
    }
}
