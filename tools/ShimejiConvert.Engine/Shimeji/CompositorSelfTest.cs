using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DesktopAICompanion.Tools.ShimejiConvert.Emit;

namespace DesktopAICompanion.Tools.ShimejiConvert.Shimeji
{
    /// <summary>
    /// Committed, IP-free test of the sprite compositor on SYNTHETIC images (solid rectangles), so the gate
    /// exercises the real compositing path without any copyrighted skin art. It proves: equal cells within the
    /// 256 px cap, uniform downscale when a frame is oversized, alpha hard-thresholded onto magenta, genuine
    /// magenta art nudged off the key, and the sheet fitting the XML budget. Compositing a REAL skin is the
    /// dev command `ShimejiConvert composite &lt;conf&gt; &lt;img&gt; &lt;out.png&gt;`.
    /// </summary>
    public static class CompositorSelfTest
    {
        public static bool Run(out string detail)
        {
            return Run(out detail, null);
        }

        /// <summary>As <see cref="Run(out string)"/>; a non-null <paramref name="onlyCase"/> runs that one named classic-route
        /// case alone (the CLI's "selftest compositor/&lt;case&gt;"), so a mutation case grades its labels without the suite's
        /// other fixtures beside them. The whole suite runs every named case as well.</summary>
        public static bool Run(out string detail, string onlyCase)
        {
            if (onlyCase != null) return RunCase(onlyCase, out detail);
            var failures = new List<string>();

            // Four synthetic frames. "big" is 400x300 so it forces a downscale below the 256 px cap.
            var owned = new Dictionary<string, Bitmap>(StringComparer.Ordinal)
            {
                { "red",        Solid(40, 60, Color.FromArgb(255, 255, 0, 0)) },
                { "magentaArt", Solid(20, 20, Color.FromArgb(255, 255, 0, 255)) },
                { "transp",     Transparent(30, 30) },
                { "big",        Solid(400, 300, Color.FromArgb(255, 0, 255, 0)) },
            };
            var poses = new List<ShimejiPose>
            {
                new ShimejiPose { Image = "red",        AnchorX = 20,  AnchorY = 60 },
                new ShimejiPose { Image = "magentaArt", AnchorX = 10,  AnchorY = 20 },
                new ShimejiPose { Image = "transp",     AnchorX = 15,  AnchorY = 30 },
                new ShimejiPose { Image = "big",        AnchorX = 200, AnchorY = 300 },
            };

            try
            {
                Func<string, Bitmap> load = delegate(string name) { return new Bitmap(owned[name]); };

                SpriteSheet sheet;
                string error;
                bool ok = SpriteSheetBuilder.Build(poses, load, false, out sheet, out error);
                if (!ok) { detail = "compositor self-test: Build failed -- " + error; return false; }

                if (sheet.CellWidth > SpriteSheetBuilder.MaxCell || sheet.CellHeight > SpriteSheetBuilder.MaxCell)
                    failures.Add(string.Format("cell {0}x{1} exceeds the {2} px cap", sheet.CellWidth, sheet.CellHeight, SpriteSheetBuilder.MaxCell));
                if (sheet.Scale >= 1.0)
                    failures.Add("expected a downscale (Scale < 1) because a 400x300 frame is present, got " + sheet.Scale);
                if (sheet.FrameIndexByKey.Count != 4)
                    failures.Add("expected 4 distinct frames, got " + sheet.FrameIndexByKey.Count);
                if (sheet.TilesX * sheet.TilesY < 4)
                    failures.Add(string.Format("grid {0}x{1} cannot hold 4 frames", sheet.TilesX, sheet.TilesY));
                if (sheet.ProjectedXmlBytes >= SpriteSheetBuilder.XmlBudgetBytes)
                    failures.Add("projected XML " + sheet.ProjectedXmlBytes + " exceeds the budget");
                if (sheet.PngBytes == null || sheet.PngBytes.Length == 0)
                    failures.Add("no PNG bytes produced");

                // Decode the produced sheet and count key colours.
                if (sheet.PngBytes != null && sheet.PngBytes.Length > 0)
                {
                    int red, green, magenta, nudged;
                    CountColours(sheet.PngBytes, out red, out green, out magenta, out nudged);
                    if (red == 0) failures.Add("opaque red art was not preserved");
                    if (green == 0) failures.Add("opaque green art (the downscaled big frame) was not preserved");
                    if (magenta == 0) failures.Add("no magenta key pixels (transparent areas were not keyed)");
                    if (nudged == 0) failures.Add("a genuine magenta art pixel was not nudged off the key (254,0,255)");
                }

                // ---- TRANSPARENT ART IS KEYED, NOT LEFT TO THE BACKGROUND (N-audit-1106-156) ----
                // The magenta count above is met by the sheet's own background clear, so it could not see the
                // keying of a sprite's transparent pixels: SourceCopy writes the sprite's pixels over that clear,
                // and an unkeyed transparent pixel lands as (0,0,0,0). A keyed sheet here holds a fully
                // transparent frame and a faint one (alpha 100, below AlphaThreshold) beside an opaque one, and
                // every pixel of the two below-threshold tiles must be exactly opaque magenta.
                var keyOwned = new Dictionary<string, Bitmap>(StringComparer.Ordinal)
                {
                    { "solid", Solid(12, 16, Color.FromArgb(255, 0, 0, 255)) },
                    { "clear", Transparent(12, 16) },
                    { "faint", Solid(12, 16, Color.FromArgb(SpriteSheetBuilder.AlphaThreshold - 28, 0, 160, 0)) },
                };
                try
                {
                    var keyPoses = new List<ShimejiPose>
                    {
                        new ShimejiPose { Image = "solid", AnchorX = 6, AnchorY = 16 },
                        new ShimejiPose { Image = "clear", AnchorX = 6, AnchorY = 16 },
                        new ShimejiPose { Image = "faint", AnchorX = 6, AnchorY = 16 },
                    };
                    SpriteSheet keyed;
                    string keyError;
                    if (!SpriteSheetBuilder.Build(keyPoses, delegate(string name) { return new Bitmap(keyOwned[name]); }, false, out keyed, out keyError))
                        failures.Add("keying fixture failed to build -- " + keyError);
                    else
                    {
                        using (var ms = new MemoryStream(keyed.PngBytes))
                        using (var decoded = new Bitmap(ms))
                        {
                            foreach (ShimejiPose p in keyPoses)
                            {
                                int tile;
                                if (!keyed.FrameIndexByKey.TryGetValue(p.FrameKey, out tile))
                                {
                                    failures.Add("keying fixture: frame '" + p.Image + "' has no tile");
                                    continue;
                                }
                                int x0 = (tile % keyed.TilesX) * keyed.CellWidth, y0 = (tile / keyed.TilesX) * keyed.CellHeight;
                                int notKey = 0, opaqueBlue = 0;
                                for (int y = y0; y < y0 + keyed.CellHeight; y++)
                                    for (int x = x0; x < x0 + keyed.CellWidth; x++)
                                    {
                                        Color c = decoded.GetPixel(x, y);
                                        if (c.A != 255 || c.R != 255 || c.G != 0 || c.B != 255) notKey++;
                                        if (c.A == 255 && c.R == 0 && c.G == 0 && c.B == 255) opaqueBlue++;
                                    }
                                if (p.Image == "solid" && opaqueBlue == 0)
                                    failures.Add("WITNESS: keying fixture: the opaque tile carries no opaque blue, so the tile geometry read is wrong");
                                else if (p.Image != "solid" && notKey > 0)
                                    failures.Add("keying: " + notKey + " pixel(s) of the " + p.Image + " tile are not exactly opaque magenta, "
                                        + "so a below-threshold sprite pixel was not keyed");
                            }
                        }
                    }
                }
                finally
                {
                    foreach (Bitmap b in keyOwned.Values) b.Dispose();
                }

                // Cells identical in CONTENT collapse to one tile, even under different image names.
                // A skin can ship the same picture twice (an Android-Shimeji template does, and a reversed
                // sequence re-lists poses it already has); deduping only by image NAME kept 559 wasted cells
                // and 20% of the XML across the shipped corpus. Placement is part of identity, so the same
                // picture at a DIFFERENT anchor must still get its own cell.
                var dupOwned = new Dictionary<string, Bitmap>(StringComparer.Ordinal)
                {
                    { "a", Solid(30, 40, Color.FromArgb(255, 10, 20, 30)) },
                    { "copyOfA", Solid(30, 40, Color.FromArgb(255, 10, 20, 30)) },   // same picture, other name
                    { "other", Solid(30, 40, Color.FromArgb(255, 90, 80, 70)) },
                };
                try
                {
                    Func<string, Bitmap> dupLoad = delegate(string name) { return new Bitmap(dupOwned[name]); };
                    var dupPoses = new List<ShimejiPose>
                    {
                        new ShimejiPose { Image = "a",       AnchorX = 15, AnchorY = 40 },
                        new ShimejiPose { Image = "copyOfA", AnchorX = 15, AnchorY = 40 },  // collapses onto "a"
                        new ShimejiPose { Image = "other",   AnchorX = 15, AnchorY = 40 },
                        new ShimejiPose { Image = "copyOfA", AnchorX = 7,  AnchorY = 40 },  // other anchor: keeps its cell
                    };
                    SpriteSheet dup;
                    string dupError;
                    if (!SpriteSheetBuilder.Build(dupPoses, dupLoad, true, out dup, out dupError))
                    {
                        failures.Add("dedupe fixture failed to build -- " + dupError);
                    }
                    else
                    {
                        int cells = 0;
                        var distinct = new HashSet<int>();
                        foreach (var kv in dup.FrameIndexByKey) distinct.Add(kv.Value);
                        cells = distinct.Count;
                        if (cells != 3)
                            failures.Add("expected 3 distinct cells after content dedupe (a+other+a-at-another-anchor), got " + cells);
                        if (dup.FrameIndexByKey.Count != 4)
                            failures.Add("all 4 pose keys must still resolve to a tile, got " + dup.FrameIndexByKey.Count);
                        int viaA, viaCopy;
                        if (dup.FrameIndexByKey.TryGetValue(dupPoses[0].FrameKey, out viaA) &&
                            dup.FrameIndexByKey.TryGetValue(dupPoses[1].FrameKey, out viaCopy) &&
                            viaA != viaCopy)
                            failures.Add("two names for the same picture at the same anchor must share one cell");
                        int viaOffset;
                        if (dup.FrameIndexByKey.TryGetValue(dupPoses[3].FrameKey, out viaOffset) &&
                            viaOffset == viaA)
                            failures.Add("the same picture at a DIFFERENT anchor must not be collapsed");
                    }
                }
                finally
                {
                    foreach (Bitmap b in dupOwned.Values) b.Dispose();
                }

                // ---- THE TILE CAP IS TESTED ON WHAT THE SHEET CARRIES, NOT ON WHAT WAS ASKED FOR ----
                // The cap used to be applied BEFORE the byte-identical collapse above, so a skin the collapse
                // would have fitted was refused outright: the Android-Shimeji templates the dedup comment
                // names duplicate their sprite files, roughly 1100 distinct FrameKeys collapsing to about
                // 600. This fixture is that shape in miniature -- MaxTiles + 40 poses that are all the SAME
                // picture at the same anchor under different names, so they collapse to one cell.
                var capOwned = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
                try
                {
                    var capPoses = new List<ShimejiPose>();
                    Bitmap one = Solid(12, 12, Color.FromArgb(255, 30, 140, 210));
                    for (int i = 0; i < SpriteSheetBuilder.MaxTiles + 40; i++)
                    {
                        string nm = "/cap" + i + ".png";
                        capOwned[nm] = new Bitmap(one);
                        capPoses.Add(new ShimejiPose { Image = nm, AnchorX = 6, AnchorY = 12, Duration = 1 });
                    }
                    one.Dispose();
                    Func<string, Bitmap> capLoad = delegate(string n) { return new Bitmap(capOwned[n]); };
                    SpriteSheet capSheet; string capErr;
                    bool capOk = SpriteSheetBuilder.Build(capPoses, capLoad, true, out capSheet, out capErr);
                    if (!capOk)
                        failures.Add("a skin of " + capPoses.Count + " duplicate frames was refused, though they "
                            + "collapse to one cell: " + capErr);
                    else
                    {
                        var cells = new HashSet<int>();
                        foreach (var kv in capSheet.FrameIndexByKey) cells.Add(kv.Value);
                        if (cells.Count != 1)
                            failures.Add("the duplicate-frame skin should occupy ONE cell, got " + cells.Count
                                + "; without that the cap assertion above proves nothing");
                        if (capSheet.FrameIndexByKey.Count != capPoses.Count)
                            failures.Add("every one of the " + capPoses.Count + " poses must still resolve to a "
                                + "tile, got " + capSheet.FrameIndexByKey.Count);
                    }

                    // And the cap must still REFUSE what genuinely does not fit, or moving it made it inert.
                    var tooMany = new List<ShimejiPose>();
                    for (int i = 0; i < SpriteSheetBuilder.MaxTiles + 40; i++)
                    {
                        string nm = "/big" + i + ".png";
                        // A genuinely different colour per frame. The first version of this used
                        // (i % 251, i*7 % 251, i*13 % 251), and 251 is prime, so the triple depends only on
                        // i mod 251: frames i and i+251 were IDENTICAL, the dedup collapsed 1064 of them to
                        // 251, and the assertion below failed against correct code. Splitting i across the
                        // three channels gives one unique colour per frame up to 16.7 million.
                        capOwned[nm] = Solid(4, 4, Color.FromArgb(255, (i >> 16) & 0xFF, (i >> 8) & 0xFF, i & 0xFF));
                        tooMany.Add(new ShimejiPose { Image = nm, AnchorX = 2, AnchorY = 4, Duration = 1 });
                    }
                    SpriteSheet bigSheet; string bigErr;
                    if (SpriteSheetBuilder.Build(tooMany, capLoad, true, out bigSheet, out bigErr))
                        failures.Add("a skin of " + tooMany.Count + " DISTINCT frames was accepted; the "
                            + SpriteSheetBuilder.MaxTiles + "-tile cap is inert");
                    else if (bigErr == null || bigErr.IndexOf("tile limit", StringComparison.OrdinalIgnoreCase) < 0)
                        failures.Add("the cap refused, but not with a tile-limit message: " + bigErr);
                }
                finally
                {
                    foreach (Bitmap b in capOwned.Values) b.Dispose();
                }

                // ---- THE SHEET CLAMP TAKES THE SMALLER RATIO, ONCE ----
                // ClampSheet used to multiply BOTH ratios into the scale, the second computed from the
                // pre-clamp size and applied to a scale the first had already reduced, so a sheet over the cap
                // on both axes was shrunk by their PRODUCT: the ~600-cell 512px template shape came out at
                // 109px cells where 163px fit every cap, the pet at two thirds of its allowed size, silently
                // (F459). Asserted on the arithmetic over a grid of shapes rather than on a 4096px fixture:
                // the shapes cover neither axis over, one axis over, and both axes over, at three scales.
                int clampCases = 0, clampEngaged = 0;
                foreach (int[] shape in new[]
                         {
                             new[] { 25, 24, 512, 512 },   // both axes over at scale 0.5: the template shape
                             new[] { 17, 16, 256, 256 },   // width over only
                             new[] { 32, 32, 300, 160 },   // both over at scale 1 and 0.85, width only at 0.5
                             new[] { 2, 40, 200, 200 },    // height over only
                             new[] { 10, 10, 100, 100 },   // neither: the clamp must leave the scale alone
                         })
                    foreach (double scale in new[] { 1.0, 0.5, 0.8505 })
                    {
                        int tx = shape[0], ty = shape[1], cw = shape[2], ch = shape[3];
                        double sheetW = tx * cw * scale, sheetH = ty * ch * scale;
                        double expected = scale * Math.Min(1.0, Math.Min(
                            SpriteSheetBuilder.MaxSheetDimension / sheetW, SpriteSheetBuilder.MaxSheetDimension / sheetH));
                        double got = SpriteSheetBuilder.ClampSheet(scale, cw, ch, tx, ty);
                        clampCases++;
                        if (expected < scale) clampEngaged++;
                        if (Math.Abs(got - expected) > 1e-9)
                            failures.Add(string.Format(
                                "ClampSheet({0}, cell {1}x{2}, tiles {3}x{4}) = {5:0.######}, expected {6:0.######} (the smaller "
                                + "ratio applied once); the ratios were compounded, over-shrinking a sheet that exceeds "
                                + "the cap on both axes", scale, cw, ch, tx, ty, got, expected));
                    }
                // WITNESS: the grid engaged the clamp in more than half its cases, or the equality above is
                // mostly checking that an untouched scale comes back untouched.
                if (clampEngaged * 2 <= clampCases)
                    failures.Add("WITNESS: the clamp grid engaged the clamp in only " + clampEngaged + " of " + clampCases
                        + " cases, so it barely tests the ratio arithmetic");

                // ---- DUPLICATE BITMAPS ARE RELEASED BEFORE THE SHEET IS DRAWN (RA-389) ----
                // Step 2 decodes one bitmap per distinct image NAME and the method-wide finally disposed them
                // all at the end, so every byte-identical duplicate the content collapse (2b) removed stayed
                // resident through the compose loop: about twice the memory the survivors need on the
                // ~1100-name template shape. Six names, three of them the same picture: the sheet must still
                // hold four cells with every name resolving to one, and only four bitmaps may be alive when the
                // compose loop starts. Asserted through the count Build records, which is the only view of the
                // peak from outside; no memory figure is claimed.
                var releaseOwned = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
                try
                {
                    Color shared = Color.FromArgb(255, 30, 60, 90);
                    releaseOwned["/d0.png"] = Solid(12, 16, shared);
                    releaseOwned["/d1.png"] = Solid(12, 16, shared);
                    releaseOwned["/d2.png"] = Solid(12, 16, shared);
                    releaseOwned["/d3.png"] = Solid(12, 16, Color.FromArgb(255, 90, 60, 30));
                    releaseOwned["/d4.png"] = Solid(12, 16, Color.FromArgb(255, 60, 90, 30));
                    releaseOwned["/d5.png"] = Solid(12, 16, Color.FromArgb(255, 30, 90, 60));
                    var releasePoses = new List<ShimejiPose>();
                    foreach (string name in new[] { "/d0.png", "/d1.png", "/d2.png", "/d3.png", "/d4.png", "/d5.png" })
                        releasePoses.Add(new ShimejiPose { Image = name, AnchorX = 6, AnchorY = 16, Duration = 1 });
                    Func<string, Bitmap> releaseLoad = delegate(string n) { return new Bitmap(releaseOwned[n]); };
                    SpriteSheet released; string releaseErr;
                    if (!SpriteSheetBuilder.Build(releasePoses, releaseLoad, true, out released, out releaseErr))
                        failures.Add("the duplicate-release fixture would not build: " + releaseErr);
                    else
                    {
                        int d0 = -1, d1 = -1, d3 = -1;
                        bool have0 = released.FrameIndexByKey.TryGetValue(releasePoses[0].FrameKey, out d0);
                        bool have1 = released.FrameIndexByKey.TryGetValue(releasePoses[1].FrameKey, out d1);
                        bool have3 = released.FrameIndexByKey.TryGetValue(releasePoses[3].FrameKey, out d3);
                        if (!have0 || !have1 || !have3 || released.FrameIndexByKey.Count != 6)
                            failures.Add("WITNESS: not every duplicate name resolves to a tile (" + released.FrameIndexByKey.Count
                                + " of 6 keys), so the release below could be hiding a lost frame");
                        else if (d0 != d1 || d0 == d3)
                            failures.Add("WITNESS: the byte-identical names did not collapse to one cell (d0=" + d0 + ", d1=" + d1
                                + ", d3=" + d3 + "), so nothing here was a duplicate to release");
                        if (SpriteSheetBuilder.LastComposeBitmapCount != 4)
                            failures.Add("Build held " + SpriteSheetBuilder.LastComposeBitmapCount + " decoded bitmaps when it began "
                                + "composing six names of four distinct pictures; the two duplicates' bitmaps stayed resident "
                                + "through the compose loop instead of being released after the content collapse");
                    }
                }
                finally
                {
                    foreach (Bitmap b in releaseOwned.Values) b.Dispose();
                }

                // ---- ROUNDING MUST NOT LAND THE SHEET PAST THE CAP ----
                // After a binding clamp, cell*scale is exactly 4096/tiles and Math.Round can take it UP: 17
                // tiles of 241px cells clamp to 240.94, round to 241, and the sheet is 4097px, which the app's
                // validator refuses ("invalid dimensions or tile geometry") while the compositor reports
                // success (F459). 289 distinct 1x241 frames keep the fixture to a few hundred KB of bitmaps and a
                // 17x4080 sheet. It is the HEIGHT that offends here (17 x 241 = 4097 tall, 17 wide), so the
                // re-fit's fitH is the smaller ratio; the F459 record's "on the offending axis" wording and the
                // code's min over both ratios coincide on this shape, as they do on every reachable one
                // (RA-391 measured 5.3M engaged shapes with 0 differing cells). The fit must come from the
                // SCALE, not from trimming the cell: the frame's anchor row (its feet) must still be the bottom
                // row of its tile.
                var tallOwned = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
                try
                {
                    var tallPoses = new List<ShimejiPose>();
                    for (int i = 0; i < 17 * 17; i++)
                    {
                        string nm = "/tall" + i + ".png";
                        // One colour per frame (the G,B pair is i), so the content dedupe keeps all 289 cells.
                        tallOwned[nm] = Solid(1, 241, Color.FromArgb(255, (i >> 16) & 0xFF, (i >> 8) & 0xFF, i & 0xFF));
                        tallPoses.Add(new ShimejiPose { Image = nm, AnchorX = 0, AnchorY = 241, Duration = 1 });
                    }
                    Func<string, Bitmap> tallLoad = delegate(string n) { return new Bitmap(tallOwned[n]); };
                    SpriteSheet tall; string tallErr;
                    if (!SpriteSheetBuilder.Build(tallPoses, tallLoad, true, out tall, out tallErr))
                        failures.Add("the 17x17 rounding fixture would not build: " + tallErr);
                    else
                    {
                        if (tall.TilesX * tall.CellWidth > SpriteSheetBuilder.MaxSheetDimension
                            || tall.TilesY * tall.CellHeight > SpriteSheetBuilder.MaxSheetDimension)
                            failures.Add("sheet " + (tall.TilesX * tall.CellWidth) + "x" + (tall.TilesY * tall.CellHeight)
                                + " exceeds the " + SpriteSheetBuilder.MaxSheetDimension + " px cap the validator enforces; "
                                + "rounding the clamped cell up landed the sheet past it");
                        if (!TileBottomRowPainted(tall.PngBytes, tall.TilesX, tall.CellWidth, tall.CellHeight, 0))
                            failures.Add("the first frame does not reach the bottom row of its cell, so the sheet was fitted "
                                + "by trimming the cell rather than by scaling the sprite, and the feet are clipped");
                        // WITNESS: the clamp engaged on this shape, or the geometry assertion is idle.
                        if (tall.Scale >= 1.0)
                            failures.Add("WITNESS: 17 tiles of 241px cells never engaged the sheet clamp (scale " + tall.Scale
                                + "), so the rounding assertion tests nothing");
                        if (tall.TilesX != 17 || tall.TilesY != 17)
                            failures.Add("WITNESS: the rounding fixture is " + tall.TilesX + "x" + tall.TilesY + " tiles, not the "
                                + "17x17 the rounding case needs");
                    }
                }
                finally
                {
                    foreach (Bitmap b in tallOwned.Values) b.Dispose();
                }

                BlankTileReservation(failures);
                CeilingClip(failures, true);
                CeilingClip(failures, false);
            }
            finally
            {
                foreach (Bitmap b in owned.Values) b.Dispose();
            }

            FileLoaderContainment(failures);
            CheckClassicPredecodeBudget(failures);
            CheckClassicDuplicateEarly(failures);

            var sb = new StringBuilder();
            sb.AppendLine("compositor self-test: 4 synthetic frames -> equal-cell magenta-keyed sheet");
            if (failures.Count == 0) { sb.Append("  cells capped, downscale applied, keying + collision correct, within budget"); detail = sb.ToString(); return true; }
            foreach (string f in failures) sb.AppendLine("  FAIL " + f);
            detail = sb.ToString();
            return false;
        }

        /// <summary>The 256 distinct frames of <see cref="BlankTileReservation"/>: 8 px wide and 256 px tall (the cell
        /// cap, so the scale stays 1), one colour each so the content collapse keeps every one, anchored bottom-centre.
        /// An image-less pose is appended when <paramref name="withImageLess"/> is set.</summary>
        internal static List<ShimejiPose> FullHeightPoses(Dictionary<string, Bitmap> owned, bool withImageLess)
        {
            var poses = new List<ShimejiPose>();
            for (int i = 0; i < 256; i++)
            {
                string name = "/full" + i + ".png";
                if (!owned.ContainsKey(name))
                    owned[name] = Solid(8, SpriteSheetBuilder.MaxCell, Color.FromArgb(255, 40, (i >> 8) & 0xFF, i & 0xFF));
                poses.Add(new ShimejiPose { Image = name, AnchorX = 4, AnchorY = SpriteSheetBuilder.MaxCell, Duration = 1 });
            }
            if (withImageLess) poses.Add(new ShimejiPose { Duration = 1 });
            return poses;
        }

        /// <summary>
        /// N-bd-codex-converter-1-01: an image-less pose's blank tile is reserved BEFORE the grid and the scale are
        /// chosen. 256 frames of 256 px cells fill a 16x16 grid exactly, 4096 rows tall: the emitter's old
        /// after-the-fact row made that 4352 rows and refused the skin on the sheet size it had just been fitted to.
        /// Built with the image-less pose, the blank tile must sit inside the grid on a tile no frame draws on and stay
        /// background, and the sheet must stay inside the side cap, the pixel cap and (measured on the encoding that
        /// holds the blank tile) the XML budget. The emitter self-test converts the same shape end to end.
        /// </summary>
        private static void BlankTileReservation(List<string> failures)
        {
            var owned = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
            try
            {
                Func<string, Bitmap> load = delegate(string n) { return new Bitmap(owned[n]); };
                SpriteSheet plain; string plainErr;
                if (!SpriteSheetBuilder.Build(FullHeightPoses(owned, false), load, true, out plain, out plainErr))
                {
                    failures.Add("WITNESS blank tile: the 256-frame full-height fixture would not build without its image-less pose: " + plainErr);
                    return;
                }
                // The validator's own cap, not the builder's bound copy: the pixel control below mutates that copy.
                if (plain.TilesX != 16 || plain.TilesY != 16 || plain.TilesY * plain.CellHeight != DesktopAICompanion.CompanionXmlValidator.MaximumImageDimension)
                    failures.Add("WITNESS blank tile: without its image-less pose the fixture is " + plain.TilesX + "x" + plain.TilesY
                        + " tiles " + (plain.TilesY * plain.CellHeight) + " rows tall, not the full 16x16 grid at the "
                        + DesktopAICompanion.CompanionXmlValidator.MaximumImageDimension + " px cap an appended row would cross");
                if (plain.FrameIndexByKey.ContainsKey(SpriteSheet.ImageLessFrameKey))
                    failures.Add("blank tile: a sheet with no image-less pose reserved a blank tile anyway");

                List<ShimejiPose> poses = FullHeightPoses(owned, true);
                SpriteSheet sheet; string error;
                if (!SpriteSheetBuilder.Build(poses, load, true, out sheet, out error))
                {
                    failures.Add("blank tile: the full-height fixture with an image-less pose was refused: " + error);
                    return;
                }
                int blank;
                var drawn = new HashSet<int>();
                foreach (ShimejiPose p in poses)
                {
                    int tile;
                    if (!string.IsNullOrEmpty(p.Image) && sheet.FrameIndexByKey.TryGetValue(p.FrameKey, out tile)) drawn.Add(tile);
                }
                if (!sheet.FrameIndexByKey.TryGetValue(SpriteSheet.ImageLessFrameKey, out blank))
                {
                    failures.Add("blank tile: Build reserved no tile for the image-less pose");
                    return;
                }
                if (drawn.Count != 256)
                    failures.Add("WITNESS blank tile: " + drawn.Count + " of the 256 drawn frames resolve to a tile");
                if (blank < 0 || blank >= sheet.TilesX * sheet.TilesY || drawn.Contains(blank))
                    failures.Add("blank tile grid: the reserved tile " + blank + " is outside the " + sheet.TilesX + "x" + sheet.TilesY
                        + " grid or shared with a drawn frame, so the grid was sized without it");
                long width = (long)sheet.TilesX * sheet.CellWidth, height = (long)sheet.TilesY * sheet.CellHeight;
                if (width > SpriteSheetBuilder.MaxSheetDimension || height > SpriteSheetBuilder.MaxSheetDimension)
                    failures.Add("blank tile dimension: the reserved sheet is " + width + "x" + height + ", past the "
                        + SpriteSheetBuilder.MaxSheetDimension + " px cap");
                // The pixel control. Build fits the two sides only, so every sheet it returns is inside the pixel cap
                // exactly when a square at the side cap is; this fixture's own pixels are far below it.
                if ((long)SpriteSheetBuilder.MaxSheetDimension * SpriteSheetBuilder.MaxSheetDimension > DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels
                    || width * height > DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels)
                    failures.Add("blank tile pixels: a sheet inside " + SpriteSheetBuilder.MaxSheetDimension + " px on both sides can exceed the "
                        + DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels + "-pixel cap, and Build fits the sides only");
                if (sheet.Base64Png != Convert.ToBase64String(sheet.PngBytes)
                    || sheet.ProjectedXmlBytes != sheet.Base64Png.Length + SpriteSheetBuilder.MarkupAllowanceBytes
                    || sheet.ProjectedXmlBytes > SpriteSheetBuilder.XmlBudgetBytes)
                    failures.Add("blank tile budget: the projected " + sheet.ProjectedXmlBytes + " bytes are not the encoding that holds the "
                        + "blank tile plus the markup allowance, or are over the " + SpriteSheetBuilder.XmlBudgetBytes + "-byte budget");
                using (var ms = new MemoryStream(sheet.PngBytes, false))
                using (var decoded = new Bitmap(ms))
                {
                    if (decoded.Width != width || decoded.Height != height)
                        failures.Add("blank tile budget: the encoded sheet is " + decoded.Width + "x" + decoded.Height + ", not the "
                            + width + "x" + height + " grid the budget was measured for");
                    else if (blank >= 0 && blank < sheet.TilesX * sheet.TilesY)
                    {
                        int painted = 0;
                        int x0 = (blank % sheet.TilesX) * sheet.CellWidth, y0 = (blank / sheet.TilesX) * sheet.CellHeight;
                        for (int y = y0; y < y0 + sheet.CellHeight; y++)
                            for (int x = x0; x < x0 + sheet.CellWidth; x++)
                                if (decoded.GetPixel(x, y).A != 0) painted++;
                        if (painted > 0)
                            failures.Add("blank tile: " + painted + " pixel(s) of the reserved tile " + blank + " are not transparent");
                    }
                }
            }
            finally
            {
                foreach (Bitmap b in owned.Values) b.Dispose();
            }
        }

        /// <summary>
        /// N-audit-1106-399: a ceiling (AnchorToTop) pose that hangs further below its grip than the cell is tall loses
        /// its lowest rows to the tile clip, and Compose records how many PAINTED rows it cut. A 40-row floor pose sets
        /// the cell; "/deep" is 64 rows gripped at row 8, so 56 rows hang from the cell top and 16 are cut. "/fits" is
        /// 40 rows gripped at 8 (32 hang) and "/padded" is /deep's size with its lowest 16 rows transparent, so its art
        /// ends exactly on the tile's last row: neither may be recorded. Run in alpha and in key mode, because the two
        /// modes define "painted" differently.
        /// </summary>
        private static void CeilingClip(List<string> failures, bool alpha)
        {
            string mode = alpha ? "alpha" : "key";
            var owned = new Dictionary<string, Bitmap>(StringComparer.Ordinal)
            {
                { "/floor.png", Solid(8, 40, Color.FromArgb(255, 200, 40, 40)) },
                { "/deep.png", Solid(8, 64, Color.FromArgb(255, 40, 200, 40)) },
                { "/fits.png", Solid(8, 40, Color.FromArgb(255, 40, 40, 200)) },
                { "/padded.png", Transparent(8, 64) },
            };
            try
            {
                using (var g = Graphics.FromImage(owned["/padded.png"]))
                {
                    g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                    using (var brush = new SolidBrush(Color.FromArgb(255, 200, 200, 40))) g.FillRectangle(brush, 0, 0, 8, 48);
                }
                var poses = new List<ShimejiPose>
                {
                    new ShimejiPose { Image = "/floor.png", AnchorX = 4, AnchorY = 40, Duration = 1 },
                    new ShimejiPose { Image = "/deep.png", AnchorX = 4, AnchorY = 8, AnchorToTop = true, Duration = 1 },
                    new ShimejiPose { Image = "/fits.png", AnchorX = 4, AnchorY = 8, AnchorToTop = true, Duration = 1 },
                    new ShimejiPose { Image = "/padded.png", AnchorX = 4, AnchorY = 8, AnchorToTop = true, Duration = 1 },
                };
                Func<string, Bitmap> load = delegate(string n) { return new Bitmap(owned[n]); };
                SpriteSheet sheet; string error;
                if (!SpriteSheetBuilder.Build(poses, load, alpha, out sheet, out error))
                {
                    failures.Add("WITNESS ceiling clip (" + mode + "): the fixture would not build: " + error);
                    return;
                }
                if (sheet.CellHeight != 40 || sheet.Scale != 1.0)
                    failures.Add("WITNESS ceiling clip (" + mode + "): the cell is " + sheet.CellHeight + " rows at scale " + sheet.Scale
                        + ", not the floor pose's 40 at scale 1 the row counts below assume");
                var tiles = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (ShimejiPose p in poses)
                {
                    int tile;
                    if (sheet.FrameIndexByKey.TryGetValue(p.FrameKey, out tile)) tiles[p.Image] = tile;
                }
                if (tiles.Count != 4 || new HashSet<int>(tiles.Values).Count != 4)
                {
                    failures.Add("WITNESS ceiling clip (" + mode + "): the four poses do not resolve to four tiles");
                    return;
                }
                int rows;
                if (!sheet.ClippedCeilingRows.TryGetValue(tiles["/deep.png"], out rows) || rows != 16)
                    failures.Add("ceiling clip (" + mode + "): the 64-row ceiling pose gripped at row 8 lost 16 painted rows to a 40-row cell, "
                        + "recorded as " + (sheet.ClippedCeilingRows.ContainsKey(tiles["/deep.png"]) ? rows.ToString() : "nothing"));
                if (sheet.ClippedCeilingRows.ContainsKey(tiles["/fits.png"]) || sheet.ClippedCeilingRows.ContainsKey(tiles["/floor.png"]))
                    failures.Add("WITNESS ceiling clip (" + mode + "): a ceiling pose that fits its cell, or the floor pose, was recorded as cut off");
                if (sheet.ClippedCeilingRows.ContainsKey(tiles["/padded.png"]))
                    failures.Add("ceiling clip painted (" + mode + "): a ceiling pose whose rows below the tile are transparent was recorded as cut off ("
                        + sheet.ClippedCeilingRows[tiles["/padded.png"]] + " rows), though the clip removed no painted pixel");
                if (!TileBottomRowPainted(sheet.PngBytes, sheet.TilesX, sheet.CellWidth, sheet.CellHeight, tiles["/padded.png"], alpha))
                    failures.Add("WITNESS ceiling clip (" + mode + "): the padded ceiling pose's art does not reach its tile's last row, so the painted "
                        + "assertion above is not at the boundary");
            }
            finally
            {
                foreach (Bitmap b in owned.Values) b.Dispose();
            }
        }

        private static void CheckCombinedSpriteBudget(List<string> failures)
        {
            var poses = new List<ShimejiPose>
            {
                new ShimejiPose { Image = "first" },
                new ShimejiPose { Image = "first", AnchorX = 1 },
                new ShimejiPose { Image = "second" },
                new ShimejiPose { Image = "third" }
            };
            int loads = 0;
            Func<string, Bitmap> load = name => { loads++; return Solid(2, 2, Color.Red); };
            SpriteSheet sheet;
            string error;
            bool built = SpriteSheetBuilder.Build(poses, load, true, 7, out sheet, out error);
            if (built || sheet != null || error == null || !error.Contains("'second'") ||
                !error.Contains("combined decoded sprite limit of 7 pixels") || loads != 2)
                failures.Add("STUDIO_COMBINED_SPRITE_PIXELS: refuse the named next distinct image before loading any later one");

            poses.RemoveAt(poses.Count - 1);
            loads = 0;
            if (!SpriteSheetBuilder.Build(poses, load, true, 8, out sheet, out error) || sheet == null || loads != 2)
                failures.Add("STUDIO_COMBINED_SPRITE_BOUNDARY: two distinct images at the limit fit even when a pose reuses an image");
        }

        private static void CheckSourceSpriteBudget(string img, List<string> failures)
        {
            string png = Path.Combine(img, "budget.png");
            using (var sprite = Solid(2, 2, Color.Red))
            {
                sprite.Save(png, ImageFormat.Png);
                sprite.Save(Path.Combine(img, "budget.bmp"), ImageFormat.Bmp);
            }
            var header = new byte[24];
            using (var input = File.OpenRead(png)) input.ReadExactly(header);
            if (!RefusedHeaderDimensions(header, 20000))
                failures.Add("STUDIO_LARGE_PNG_HEADER: the production budget must refuse the declared 20000x20000 dimensions");
            if (!RefusedHeaderDimensions(header, 65536))
                failures.Add("STUDIO_PIXEL_PRODUCT_WIDTH: a pixel count above Int32.MaxValue must still exceed the limit");

            var load = SpriteSheetBuilder.FileLoader(img, 3);
            bool pngRefusedByLoader = RefusedForPixels(() => load("/budget.png"));
            using (var file = File.OpenRead(png))
            using (var input = new CountingReadStream(file))
            {
                // The PNG is valid. A decoder that reads it after the header rewind adds to BytesRead,
                // even when it later seeks back and the decoded-dimension check gives the same refusal.
                if (!RefusedForPixels(() => SpriteSheetBuilder.ReadSourceSprite(input, 3)) ||
                    input.BytesRead != header.Length || !pngRefusedByLoader)
                    failures.Add("STUDIO_PNG_PIXEL_BUDGET: FileLoader must refuse the PNG and its reader must stop at the header");
            }
            if (!RefusedForPixels(() => load("/budget.bmp")))
                failures.Add("STUDIO_DECODED_PIXEL_BUDGET: the other source format must be refused before copying");
            using (var allowed = SpriteSheetBuilder.FileLoader(img, 4)("/budget.png"))
                if (allowed.Width != 2 || allowed.Height != 2 || allowed.GetPixel(0, 0).ToArgb() != Color.Red.ToArgb())
                    failures.Add("STUDIO_PIXEL_BOUNDARY: a sprite at the limit must retain its dimensions and pixels");
        }

        private static bool RefusedHeaderDimensions(byte[] pngHeader, int side)
        {
            byte[] header = (byte[])pngHeader.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16, 4), side);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20, 4), side);
            try { SpriteSheetBuilder.CheckPngSourceSize(header, DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels); }
            catch (InvalidDataException ex) { return ex.Message.Contains(side + "x" + side) && ex.Message.Contains("source image limit"); }
            return false;
        }

        // Wrap the stream so all reads, including the base Stream's span and single-byte reads,
        // reach the same counter. The caller owns the file.
        private sealed class CountingReadStream : Stream
        {
            private readonly Stream source;
            internal CountingReadStream(Stream source) { this.source = source; }
            internal long BytesRead { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = source.Read(buffer, offset, count);
                BytesRead += read;
                return read;
            }
            public override long Position { get { return source.Position; } set { source.Position = value; } }
            public override long Seek(long offset, SeekOrigin origin) { return source.Seek(offset, origin); }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return source.CanSeek; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return source.Length; } }
            public override void Flush() { }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        private static bool RefusedForPixels(Func<Bitmap> load)
        {
            try
            {
                using (load()) { }
                return false;
            }
            catch (InvalidDataException ex) { return ex.Message.Contains("source image limit"); }
            catch (ArgumentException) { return false; }
            catch (OutOfMemoryException) { return false; }
            catch (ExternalException) { return false; }
        }

        /// <summary>N-audit-1106-161: FileLoader reads a pose image inside the skin's img folder only. A name that
        /// climbs out ("/../outside.png") or is rooted once its leading separator is trimmed ("/C:/...") is refused by
        /// name before anything is read; a name that stays inside, a ".." included, still loads (WITNESS).</summary>
        private static void FileLoaderContainment(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "compositor-loader-" + Guid.NewGuid().ToString("N"));
            string img = Path.Combine(root, "img");
            string outside = Path.Combine(root, "outside.png");
            try
            {
                Directory.CreateDirectory(Path.Combine(img, "sub"));
                CheckSourceSpriteBudget(img, failures);
                CheckCombinedSpriteBudget(failures);
                using (Bitmap b = Solid(4, 6, Color.FromArgb(255, 10, 200, 30))) b.Save(Path.Combine(img, "inside.png"), ImageFormat.Png);
                using (Bitmap b = Solid(5, 7, Color.FromArgb(255, 200, 10, 30))) b.Save(outside, ImageFormat.Png);
                // A sibling whose name starts with the img folder's: contained by text prefix alone, it would pass.
                Directory.CreateDirectory(Path.Combine(root, "img-other"));
                using (Bitmap b = Solid(5, 7, Color.FromArgb(255, 200, 10, 30))) b.Save(Path.Combine(root, "img-other", "x.png"), ImageFormat.Png);
                Func<string, Bitmap> load = SpriteSheetBuilder.FileLoader(img);
                foreach (string escaping in new[] { "/../outside.png", "/sub/../../outside.png", "/" + outside.Replace('\\', '/'), "/../img-other/x.png" })
                {
                    string refusal = null;
                    try { using (load(escaping)) { } }
                    catch (InvalidDataException error) { refusal = error.Message; }
                    catch (Exception error) { refusal = "(" + error.GetType().Name + ") " + error.Message; }
                    if (refusal == null || refusal.IndexOf("resolves outside the skin's img folder", StringComparison.Ordinal) < 0)
                        failures.Add("loader containment: a pose image outside the img folder was read or refused for another reason: "
                            + escaping + " -> " + (refusal ?? "read"));
                }
                foreach (string inside in new[] { "/inside.png", "/sub/../inside.png", "inside.png" })
                {
                    try
                    {
                        using (Bitmap read = load(inside))
                            if (read.Width != 4 || read.Height != 6)
                                failures.Add("WITNESS loader containment: an image inside the img folder read as " + read.Width + "x" + read.Height + ": " + inside);
                    }
                    catch (Exception error)
                    {
                        failures.Add("WITNESS loader containment: an image inside the img folder was refused: " + inside + " -> " + error.Message);
                    }
                }
                FileLoaderLongPath(img, failures);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static void FileLoaderLongPath(string img, List<string> failures)
        {
            string deep = img;
            while (Path.Combine(deep, "n1.png").Length < 260)
                deep = Path.Combine(deep, "classic-sprite-directory");
            Directory.CreateDirectory(deep);
            string sprite = Path.Combine(deep, "n1.png");
            File.Copy(Path.Combine(img, "inside.png"), sprite);
            try
            {
                using (Bitmap read = SpriteSheetBuilder.FileLoader(deep)("/n1.png"))
                using (File.Open(sprite, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (read.Width != 4 || read.Height != 6 || read.GetPixel(0, 0).ToArgb() != Color.FromArgb(255, 10, 200, 30).ToArgb())
                        failures.Add("CLASSIC_LONG_SPRITE: the detached bitmap differs from the fixture");
                }
            }
            catch (Exception error)
            {
                failures.Add("CLASSIC_LONG_SPRITE: " + error.GetType().Name + ": " + error.Message);
            }
        }

        private static bool RunCase(string name, out string detail)
        {
            var failures = new List<string>();
            if (name == "classic-predecode-budget") CheckClassicPredecodeBudget(failures);
            else if (name == "classic-duplicate-early") CheckClassicDuplicateEarly(failures);
            else
            {
                detail = "compositor self-test unknown case: " + name;
                return false;
            }
            var sb = new StringBuilder("compositor self-test: case " + name + Environment.NewLine);
            if (name == "classic-predecode-budget")
                sb.AppendLine("  classic predecode: reads after the sheet was built (the emitter's): " + _classicEmitterPhaseReads);
            foreach (string f in failures) sb.AppendLine("  FAIL " + f);
            if (failures.Count == 0) sb.Append("  compositor PASS " + name);
            detail = sb.ToString().TrimEnd();
            return failures.Count == 0;
        }

        // ---- N-converter-classic-predecode-budget-01 ----
        // Through ShimejiEngine.ConvertSkin's own wiring with its combined decoded sprite budget lowered: one classic action
        // showing two 4 x 4 PNGs (16 pixels each), /a.png, /b.png and /a.png again at another anchor (a distinct pose of a
        // held image: PosesToComposite already folds a repeat at the same anchor). The compositor must reuse the /a.png it
        // holds: loading it again asks the budget for 16 more pixels where none are left at 32, which refuses the skin before
        // any third decode, so this case fails through the refusal, not through the decode list (measured by the conv-1208
        // mutation rows). At a budget of 31 the second needs 16 where 15 are left, and its PNG header
        // says so: it is refused by name with no decode of its own (both files opened, both headers read, /a.png alone
        // decoded). At 32 the second meets exactly what is left: the skin converts, and the compositor's phase (every read
        // before Build's "built" mark) decodes exactly /a.png then /b.png, once each, with one mark. The reads after the mark
        // are the emitter's (its icon, PetEmitter.BuildHeader through the plain loader): identified and printed with the
        // case's verdict, not asserted, so an emitter change is not this label's. ConvertSkin handing Build the plain
        // loader, or the budget-aware loader ignoring what is left, decodes /b.png before refusing it, which the first pair's
        // sequence shows; a pre-decode check that refuses equality fails the second pair.
        private static string _classicEmitterPhaseReads = "not run";

        private static void CheckClassicPredecodeBudget(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "classic-predecode-" + Guid.NewGuid().ToString("N"));
            string conf = Path.Combine(root, "conf"), img = Path.Combine(root, "img");
            var reads = new List<string>();
            Action<string, string> previous = SpriteSheetBuilder.SourceSpriteReadForSelfTest;
            try
            {
                Directory.CreateDirectory(conf);
                Directory.CreateDirectory(img);
                File.WriteAllText(Path.Combine(conf, "actions.xml"), ClassicActionsXml(
                    "<Action Name=\"Stand\" Type=\"Stay\" BorderType=\"Floor\"><Animation>"
                    + "<Pose Image=\"/a.png\" ImageAnchor=\"2,4\" Velocity=\"0,0\" Duration=\"5\" />"
                    + "<Pose Image=\"/b.png\" ImageAnchor=\"2,4\" Velocity=\"0,0\" Duration=\"5\" />"
                    + "<Pose Image=\"/a.png\" ImageAnchor=\"1,4\" Velocity=\"0,0\" Duration=\"5\" /></Animation></Action>"), new UTF8Encoding(false));
                using (Bitmap b = Solid(4, 4, Color.FromArgb(255, 200, 40, 40))) b.Save(Path.Combine(img, "a.png"), ImageFormat.Png);
                using (Bitmap b = Solid(4, 4, Color.FromArgb(255, 40, 40, 200))) b.Save(Path.Combine(img, "b.png"), ImageFormat.Png);
                SpriteSheetBuilder.SourceSpriteReadForSelfTest = (stage, image) => reads.Add(stage + " " + image);

                string error;
                ConversionResult over = ShimejiEngine.ConvertSkin(conf, img, "Budget", out error, true, 31);
                string overReads = string.Join(", ", reads);
                if (over != null || error != "sprite '/b.png' would exceed the combined decoded sprite limit of 31 pixels (16 already loaded, 16 in this sprite)."
                    || overReads != "open /a.png, header /a.png, decode /a.png, open /b.png, header /b.png")
                    failures.Add("CLASSIC_PREDECODE_BUDGET: the classic sprite that crosses the remaining budget was decoded or not refused by name ("
                        + overReads + "; " + (error ?? "converted") + ")");

                reads.Clear();
                ConversionResult exact = ShimejiEngine.ConvertSkin(conf, img, "Budget", out error, true, 32);
                const string BuiltMark = "built ";
                int built = reads.IndexOf(BuiltMark);
                List<string> compositorPhase = built < 0 ? new List<string>(reads) : reads.GetRange(0, built);
                string decodes = string.Join(", ", compositorPhase.FindAll(r => r.StartsWith("decode ", StringComparison.Ordinal)));
                _classicEmitterPhaseReads = built < 0 ? "(no sheet was built)" : string.Join(", ", reads.GetRange(built + 1, reads.Count - built - 1));
                if (exact == null || !exact.Accepted || built < 0 || reads.LastIndexOf(BuiltMark) != built
                    || decodes != "decode /a.png, decode /b.png")
                    failures.Add("CLASSIC_PREDECODE_BOUNDARY: two classic sprites exactly filling the budget were not both decoded and converted ("
                        + "compositor phase decodes: " + decodes + "; marks: " + reads.FindAll(r => r == BuiltMark).Count
                        + "; after the sheet: " + _classicEmitterPhaseReads + "; "
                        + (exact == null ? error : exact.Accepted ? "accepted" : "not accepted: " + exact.Error) + ")");
            }
            catch (Exception ex) { failures.Add("CLASSIC_PREDECODE: the fixture threw -- " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                SpriteSheetBuilder.SourceSpriteReadForSelfTest = previous;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // ---- N-converter-duplicate-action-early-01, classic route ----
        // A sounded classic skin with two top-level actions named Stand, through ConvertSkin: refused with the emitter's own
        // wording before any sprite is opened and before ShimejiEngine.BakerFactory builds the sound baker (the real one probes
        // for ffmpeg in its constructor). The control renames the second action: the same skin then reads its sprites and
        // converts. Its baker count is printed, not asserted: "a sounded skin builds its baker" is the burn-tools row's guard
        // in the aggregate run (it would fail here too, beside its own label), and the early-check mutant's own failure
        // line shows the counter live (one baker built before the emitter's late refusal). The emitter's own refusal keeps
        // its guard in EmitterSelfTest, which calls PetEmitter.Emit.
        private static void CheckClassicDuplicateEarly(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "classic-duplicate-" + Guid.NewGuid().ToString("N"));
            string conf = Path.Combine(root, "conf"), img = Path.Combine(root, "img", "Dup");
            var reads = new List<string>();
            int bakers = 0;
            Action<string, string> previousReads = SpriteSheetBuilder.SourceSpriteReadForSelfTest;
            Func<string, string, SoundBaker> previousFactory = ShimejiEngine.BakerFactory;
            try
            {
                Directory.CreateDirectory(conf);
                Directory.CreateDirectory(img);
                using (Bitmap b = Solid(40, 60, Color.FromArgb(255, 200, 40, 40))) b.Save(Path.Combine(img, "n1.png"), ImageFormat.Png);
                using (Bitmap b = Solid(40, 60, Color.FromArgb(255, 40, 40, 200))) b.Save(Path.Combine(img, "n2.png"), ImageFormat.Png);
                Func<string, string> actions = second => ClassicActionsXml(
                    "<Action Name=\"Stand\" Type=\"Stay\" BorderType=\"Floor\"><Animation>"
                    + "<Pose Image=\"/n1.png\" ImageAnchor=\"20,60\" Velocity=\"0,0\" Duration=\"250\" Sound=\"/hi.wav\" /></Animation></Action>"
                    + "<Action Name=\"" + second + "\" Type=\"Stay\" BorderType=\"Floor\"><Animation>"
                    + "<Pose Image=\"/n2.png\" ImageAnchor=\"20,60\" Velocity=\"0,0\" Duration=\"250\" /></Animation></Action>");
                SpriteSheetBuilder.SourceSpriteReadForSelfTest = (stage, image) => reads.Add(stage + " " + image);
                ShimejiEngine.BakerFactory = delegate(string searchRoot, string imageSet)
                {
                    bakers++;
                    return SoundBaker.WithoutTranscoder(searchRoot);
                };

                string error;
                File.WriteAllText(Path.Combine(conf, "actions.xml"), actions("Stand"), new UTF8Encoding(false));
                ConversionResult duplicate = ShimejiEngine.ConvertSkin(conf, img, "Duplicate", out error);
                if (duplicate != null || error != "Duplicate action name 'Stand'. Give each top-level action its own name."
                    || reads.Count != 0 || bakers != 0)
                    failures.Add("CLASSIC_DUPLICATE_EARLY: two top-level actions named Stand were not refused by name before any sprite was read and before the sound baker was built ("
                        + reads.Count + " sprite reads, " + bakers + " bakers; " + (error ?? "converted") + ")");

                reads.Clear();
                bakers = 0;
                File.WriteAllText(Path.Combine(conf, "actions.xml"), actions("Rest"), new UTF8Encoding(false));
                ConversionResult unique = ShimejiEngine.ConvertSkin(conf, img, "Unique", out error);
                int decodes = reads.FindAll(r => r.StartsWith("decode ", StringComparison.Ordinal)).Count;
                if (unique == null || !unique.Accepted || decodes == 0)
                    failures.Add("CLASSIC_DUPLICATE_CONTROL: the same sounded skin with unique action names did not read its sprites and convert ("
                        + decodes + " decodes, " + bakers + " bakers; " + (unique == null ? error : unique.Accepted ? "accepted" : "not accepted: " + unique.Error) + ")");
            }
            catch (Exception ex) { failures.Add("CLASSIC_DUPLICATE: the fixture threw -- " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                SpriteSheetBuilder.SourceSpriteReadForSelfTest = previousReads;
                ShimejiEngine.BakerFactory = previousFactory;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static string ClassicActionsXml(string actions)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<Mascot xmlns=\"http://www.group-finity.com/Mascot\"><ActionList>"
                + actions + "</ActionList></Mascot>";
        }

        private static Bitmap Solid(int w, int h, Color c)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) { g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy; g.Clear(c); }
            return bmp;
        }

        /// <summary>True when the bottom row of the given tile carries any pixel with alpha, i.e. the frame's
        /// anchor row was drawn rather than clipped off.</summary>
        private static bool TileBottomRowPainted(byte[] png, int tilesX, int cellW, int cellH, int tile)
        {
            return TileBottomRowPainted(png, tilesX, cellW, cellH, tile, true);
        }

        /// <summary>As above, for either mode: in key mode every pixel is opaque, so painted means not the magenta key.</summary>
        private static bool TileBottomRowPainted(byte[] png, int tilesX, int cellW, int cellH, int tile, bool alpha)
        {
            using (var ms = new MemoryStream(png, false))
            using (var bmp = new Bitmap(ms))
            {
                int x0 = (tile % tilesX) * cellW;
                int y = (tile / tilesX) * cellH + cellH - 1;
                if (y >= bmp.Height) return false;
                for (int x = x0; x < x0 + cellW && x < bmp.Width; x++)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (alpha ? c.A != 0 : !(c.R == 255 && c.G == 0 && c.B == 255)) return true;
                }
                return false;
            }
        }

        private static Bitmap Transparent(int w, int h)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) { g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy; g.Clear(Color.FromArgb(0, 0, 0, 0)); }
            return bmp;
        }

        private static void CountColours(byte[] png, out int red, out int green, out int magenta, out int nudged)
        {
            red = green = magenta = nudged = 0;
            using (var ms = new MemoryStream(png))
            using (var raw = new Bitmap(ms))
            using (var bmp = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) { g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy; g.DrawImage(raw, 0, 0); }
                var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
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
                            byte b = buf[i + 0], gg = buf[i + 1], r = buf[i + 2];
                            if (r == 255 && gg == 0 && b == 0) red++;
                            else if (r == 0 && gg == 255 && b == 0) green++;
                            else if (r == 255 && gg == 0 && b == 255) magenta++;
                            else if (r == 254 && gg == 0 && b == 255) nudged++;
                        }
                    }
                }
                finally { bmp.UnlockBits(data); }
            }
        }
    }
}
