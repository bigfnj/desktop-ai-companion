using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using DesktopAICompanion.Tools.ShimejiConvert.Emit;

namespace DesktopAICompanion.Tools.ShimejiConvert.Shimeji
{
    /// <summary>
    /// Committed, IP-free test of the Android-Shimeji bundle path. Three parts, no copyrighted art:
    ///   1) PARSE: map a synthetic manifest.json + animation.json (in memory, no sprites) and assert the
    ///      ShimejiConfig -- action Type/Class/BorderType, per-frame dx/dy velocity, bottom-centre anchor,
    ///      the filePattern -&gt; "/0000.png" image name, and FALL -&gt; Class "Fall".
    ///   2) END-TO-END: write that bundle to a temp dir with tiny solid-colour PNG sprites and run
    ///      <see cref="BundleConverter.ConvertBundle"/>, asserting the pet is ACCEPTED, alpha-transparent,
    ///      and has the expected animation count. The sprites are PNG so this half exercises the compositor
    ///      through WIC; real bundles ship WebP, which WIC must NOT decode (it drops the alpha on some
    ///      machines -- see WebPLoader), so this half deliberately routes around dwebp.
    ///   3) THE WEBP PATH: one committed 4x4 lossless WebP with alpha goes through
    ///      <see cref="WebPLoader.Decode"/>, the same entry the compositor uses for .webp, so FindDwebp, the
    ///      process spawn, the '-o -' stdout stream and both bounds execute in the gate. Until 2026-09-29
    ///      nothing did, and a missing or broken dwebp passed SELFTEST while every real bundle import
    ///      failed (F445).
    /// </summary>
    public static class BundleSelfTest
    {
        private const int SpriteW = 32;
        private const int SpriteH = 40;

        // A 4x4 lossless WebP with alpha: fully transparent except an opaque rgb(200,40,40) 2x2 block at
        // (1,1)-(2,2). Generated 2026-09-29 with ImageMagick 7 from a synthetic image
        // (`magick -size 4x4 xc:none -fill "rgb(200,40,40)" -draw "rectangle 1,1 2,2"
        // -define webp:lossless=true -define webp:exact=true`), so it is IP-free, and decoded once with the
        // bundled dwebp to confirm the corner reads alpha 0 and the block alpha 255 before it was committed.
        private static readonly byte[] TinyWebPWithAlpha =
        {
            0x52, 0x49, 0x46, 0x46, 0x20, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x4C,
            0x14, 0x00, 0x00, 0x00, 0x2F, 0x03, 0xC0, 0x00, 0x10, 0x0F, 0x30, 0x28, 0x83, 0x3C, 0x28, 0xF3,
            0x1F, 0xF0, 0x18, 0x83, 0x88, 0xFE, 0x87, 0x01,
        };

        // A four-animation synthetic bundle: a stand hub, a walk (locomotion), an AIR fall, and a USER drag.
        private const string ManifestJson =
            "{\"name\":\"SelfTest Skin\",\"author\":{\"name\":\"tester\"}," +
            "\"license\":{\"type\":\"CUSTOM\"}," +
            "\"sprites\":{\"basePath\":\"sprites/\",\"filePattern\":\"%04d.png\",\"spriteCount\":6,\"size\":[32,40]}}";

        private const string AnimationJson =
            "{\"default_animation\":\"stand\",\"initial_candidates\":[\"fall\"],\"animations\":[" +
              "{\"key\":\"stand\",\"type\":\"GROUND\",\"subtype\":\"STAND\",\"loop\":\"ONESHOT\",\"direction\":\"ANY\"," +
                "\"frames\":[{\"sprite\":0,\"durationTicks\":30},{\"sprite\":1,\"durationTicks\":5}]}," +
              "{\"key\":\"walk_left\",\"type\":\"GROUND\",\"subtype\":\"WALK\",\"loop\":\"LOOP\",\"direction\":\"LEFT\"," +
                "\"frames\":[{\"sprite\":2,\"dx\":-2,\"durationTicks\":7},{\"sprite\":3,\"dx\":-2,\"durationTicks\":7}]}," +
              "{\"key\":\"fall\",\"type\":\"AIR\",\"subtype\":\"FALL\",\"loop\":\"LOOP\",\"direction\":\"ANY\"," +
                "\"frames\":[{\"sprite\":4,\"dy\":10,\"durationTicks\":4}]}," +
              "{\"key\":\"drag\",\"type\":\"USER\",\"subtype\":\"DRAG\",\"loop\":\"LOOP\",\"direction\":\"ANY\"," +
                "\"frames\":[{\"sprite\":5,\"durationTicks\":8}]}" +
            "]}";

        public static bool Run(out string detail)
        {
            return Run(out detail, null);
        }

        /// <summary>As <see cref="Run(out string)"/>; a non-null <paramref name="onlyCase"/> runs that one named budget case
        /// alone (the CLI's "selftest bundle/&lt;case&gt;"), so a mutation case grades its labels without the suite's other
        /// fixtures beside them. The whole suite runs both cases as well.</summary>
        public static bool Run(out string detail, string onlyCase)
        {
            if (onlyCase != null) return RunCase(onlyCase, out detail);
            var failures = new List<string>();
            // Checks this machine could not run, printed on every run, pass or fail.
            var degraded = new List<string>();

            // ---- 1) parse mapping (no sprites needed) ----
            BundleInfo info;
            ShimejiConfig config;
            try { config = BundleParser.ParseJson(ManifestJson, AnimationJson, out info); }
            catch (Exception ex) { detail = "bundle self-test: ParseJson threw -- " + ex.Message; return false; }

            if (info.SpriteWidth != SpriteW || info.SpriteHeight != SpriteH)
                failures.Add(string.Format("manifest size {0}x{1}, expected {2}x{3}", info.SpriteWidth, info.SpriteHeight, SpriteW, SpriteH));
            if (config.Actions.Count != 4)
                failures.Add("expected 4 actions, got " + config.Actions.Count);

            ShimejiAction stand = ByName(config, "stand");
            ShimejiAction walk = ByName(config, "walk_left");
            ShimejiAction fall = ByName(config, "fall");
            ShimejiAction drag = ByName(config, "drag");

            CheckAction(failures, stand, "stand", "Stay", null, "Floor");
            CheckAction(failures, walk, "walk_left", "Move", null, "Floor");
            CheckAction(failures, fall, "fall", "Animate", "Fall", null);   // AIR -> no border; FALL -> Class Fall
            CheckAction(failures, drag, "drag", "Animate", "Dragged", null); // USER -> no border; DRAG -> Class Dragged

            // every action must land in Group1 (nothing in a bundle carries the Group2/3 state signals)
            foreach (ShimejiAction a in config.Actions)
                if (a != null && a.Group != FidelityGroup.Group1)
                    failures.Add(a.Name + " classified " + a.Group + ", expected Group1");

            if (stand != null && stand.Animations.Count > 0 && stand.Animations[0].Poses.Count > 0)
            {
                ShimejiPose p0 = stand.Animations[0].Poses[0];
                if (p0.Image != "/0000.png") failures.Add("stand frame 0 image '" + p0.Image + "', expected /0000.png");
                if (p0.Duration != 30) failures.Add("stand frame 0 duration " + p0.Duration + ", expected 30");
                if (p0.AnchorX != SpriteW / 2 || p0.AnchorY != SpriteH)
                    failures.Add(string.Format("stand anchor {0},{1}, expected bottom-centre {2},{3}", p0.AnchorX, p0.AnchorY, SpriteW / 2, SpriteH));
            }
            else failures.Add("stand has no poses");

            if (walk != null && walk.Animations.Count > 0 && walk.Animations[0].Poses.Count == 2)
            {
                if (walk.Animations[0].Poses[0].VelX != -2) failures.Add("walk dx not carried to VelX (-2)");
                if (walk.Animations[0].Poses[1].Image != "/0003.png") failures.Add("walk frame 1 image '" + walk.Animations[0].Poses[1].Image + "', expected /0003.png");
            }
            else failures.Add("walk_left should have 2 poses");

            if (fall != null && fall.Animations.Count > 0 && fall.Animations[0].Poses.Count > 0)
                if (fall.Animations[0].Poses[0].VelY != 10) failures.Add("fall dy not carried to VelY (10)");

            // config.Poses must gather every frame (2+2+1+1 = 6), mirroring ShimejiParser.
            if (config.Poses.Count != 6) failures.Add("config.Poses = " + config.Poses.Count + ", expected 6");

            // The bundle's own loop declaration travels out as PlaysOnce, apart from the Type the subtype
            // mapping picks (a CLIMB is Type "Animate" whether ONESHOT or LOOP): the emitter's mount-prefix rule
            // reads that flag, and a declared whole-block loop must never be read as a one-shot.
            if (stand != null && !stand.PlaysOnce)
                failures.Add("stand declares loop ONESHOT but does not read as PlaysOnce; the emitter's mount-prefix rule would never see a one-shot bundle animation");
            if (walk != null && walk.PlaysOnce)
                failures.Add("WITNESS: walk_left declares loop LOOP yet reads as PlaysOnce, so the flag is not the loop declaration");

            // ---- 2) end-to-end convert through the real pipeline (WIC decodes the PNG sprites) ----
            string tempDir = Path.Combine(Path.GetTempPath(), "shimeji-bundle-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                WriteSyntheticBundle(tempDir);

                if (!BundleConverter.IsBundle(tempDir)) failures.Add("IsBundle returned false for a real bundle dir");

                string error;
                ConversionResult r = BundleConverter.ConvertBundle(tempDir, "SelfTest Skin", out error);
                if (r == null)
                {
                    failures.Add("ConvertBundle returned null: " + error);
                }
                else
                {
                    if (!r.Accepted) failures.Add("pet not ACCEPTED (valid=" + r.Valid + ", roundtrip=" + r.RoundTrips +
                        ", unreachable=" + (r.Graph != null ? r.Graph.Unreachable.Count : -1) + ", err=" + r.Error + ")");
                    if (r.Root == null || r.Root.Image == null || r.Root.Image.Transparency != "Alpha")
                        failures.Add("expected <transparency>Alpha (WebP alpha), got " +
                            (r.Root != null && r.Root.Image != null ? r.Root.Image.Transparency : "<none>"));
                    int anims = r.Root != null && r.Root.Animations != null && r.Root.Animations.Animation != null
                        ? r.Root.Animations.Animation.Length : 0;
                    // 2 floor spokes (stand, walk_left) + fall + drag + kill + sync + turn = 7
                    if (anims != 7) failures.Add("expected 7 animations, got " + anims);
                    // WITNESS for part 4 below: a bundle whose sprites all match the manifest is not told
                    // anything was re-anchored.
                    if (r.Residue != null && r.Residue.Notes.Exists(s => s.IndexOf("anchored to their own pixels", StringComparison.Ordinal) >= 0))
                        failures.Add("WITNESS: the uniform bundle's residue reports re-anchored sprites although every sprite matches the manifest");
                }

                string duplicateDir = Path.Combine(tempDir, "duplicate");
                WriteDuplicateKeyFixture(duplicateDir);
                ConversionResult duplicate = BundleConverter.ConvertBundle(duplicateDir, "Duplicate", out error);
                if (duplicate != null || error != "Duplicate action name 'stand'. Give each top-level action its own name.")
                    failures.Add("BUNDLE_DUPLICATE_KEY: duplicate animation keys must return no document and name the repeated key (" + error + ")");
            }
            catch (Exception ex)
            {
                failures.Add("end-to-end convert threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { /* best-effort cleanup */ }
            }

            // ---- 4) ANCHORS COME FROM THE DECODED SPRITES, NOT FROM THE MANIFEST ----
            // A bundle anchors every pose at (width/2, height) of the manifest's declared size. Five of 948 real
            // bundles ship sprites that disagree with their own manifest, and the cell height came from that
            // anchor while the width came from the real bitmap: a shorter sprite was drawn at the cell top and
            // floated above the floor by the difference, a taller one lost its bottom rows to the tile clip,
            // and the pet was ACCEPTED (F444). This bundle declares 32x40 and ships sprite 0 at 24 rows and
            // sprite 2 at 48. The cell must be 48 tall (the tallest real sprite), and every sprite's lowest
            // painted row must sit on the SAME line, four rows above the cell bottom (WritePng leaves a 4px
            // transparent border): that is the feet on the floor, whatever the sprite's height.
            string mixedDir = Path.Combine(Path.GetTempPath(), "shimeji-bundle-mixed-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                WriteSyntheticBundle(mixedDir, new[] { 24, SpriteH, 48, SpriteH, SpriteH, SpriteH });
                string mixedError;
                ConversionResult m = BundleConverter.ConvertBundle(mixedDir, "Mixed Skin", out mixedError);
                if (m == null)
                    failures.Add("the mixed-size bundle failed to convert: " + mixedError);
                else if (!m.Accepted)
                    failures.Add("the mixed-size bundle was not ACCEPTED: " + m.Error);
                else
                {
                    using (var ms = new MemoryStream(Convert.FromBase64String(m.Root.Image.Png)))
                    using (var sheetBmp = new Bitmap(ms))
                    {
                        int tilesX = m.Root.Image.TilesX;
                        int cw = sheetBmp.Width / tilesX;
                        int ch = sheetBmp.Height / m.Root.Image.TilesY;
                        if (ch != 48)
                            failures.Add("the mixed-size bundle's cell is " + ch + " rows tall; the tallest decoded sprite is 48, so "
                                + "the manifest's 40 won and the tall sprite lost its bottom rows");
                        XmlData.AnimationNode standAnim = AnimationNamed(m, "stand");
                        XmlData.AnimationNode walkAnim = AnimationNamed(m, "walk") ?? AnimationNamed(m, "walk_left");
                        if (standAnim == null || standAnim.Sequence == null || standAnim.Sequence.Frame == null
                            || standAnim.Sequence.Frame.Length < 2 || walkAnim == null || walkAnim.Sequence == null
                            || walkAnim.Sequence.Frame == null || walkAnim.Sequence.Frame.Length < 1)
                            failures.Add("the mixed-size bundle lost the animations the anchor assertions need (stand with 2 frames, walk with 1+)");
                        else
                        {
                            int floorRow = ch - 1 - 4;
                            int shortRow = LowestPaintedRow(sheetBmp, tilesX, cw, ch, standAnim.Sequence.Frame[0]);
                            int normalRow = LowestPaintedRow(sheetBmp, tilesX, cw, ch, standAnim.Sequence.Frame[1]);
                            int tallRow = LowestPaintedRow(sheetBmp, tilesX, cw, ch, walkAnim.Sequence.Frame[0]);
                            if (shortRow != floorRow)
                                failures.Add("the 24-row sprite's feet are on row " + shortRow + " of a " + ch + "-row cell, not on the "
                                    + "floor line (" + floorRow + "): its anchor came from the manifest, so it floats above the floor");
                            if (normalRow != floorRow)
                                failures.Add("the 40-row sprite's feet are on row " + normalRow + ", not on the floor line (" + floorRow + ")");
                            if (tallRow != floorRow)
                                failures.Add("the 48-row sprite's feet are on row " + tallRow + ", not on the floor line (" + floorRow
                                    + "): it was clipped to the manifest's height instead of anchored to its own");
                        }
                    }
                    if (!m.Residue.Notes.Exists(s => s.IndexOf("anchored to their own pixels", StringComparison.Ordinal) >= 0
                                                     && s.IndexOf("/0000.png", StringComparison.Ordinal) >= 0
                                                     && s.IndexOf("/0002.png", StringComparison.Ordinal) >= 0))
                        failures.Add("the residue does not name the two sprites that disagree with the manifest");
                }
            }
            catch (Exception ex)
            {
                failures.Add("mixed-size bundle convert threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(mixedDir)) Directory.Delete(mixedDir, true); } catch { /* best-effort cleanup */ }
            }

            // ---- 3) the WebP path itself: FindDwebp, the process spawn, the '-o -' stream, both bounds ----
            string webpDir = Path.Combine(Path.GetTempPath(), "shimeji-webp-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(webpDir);
                string webpPath = Path.Combine(webpDir, "0000.webp");
                File.WriteAllBytes(webpPath, TinyWebPWithAlpha);
                using (Bitmap decoded = WebPLoader.Decode(webpPath))
                {
                    if (decoded.Width != 4 || decoded.Height != 4)
                        failures.Add("dwebp-decoded WebP is " + decoded.Width + "x" + decoded.Height + ", expected 4x4");
                    else
                    {
                        Color corner = decoded.GetPixel(0, 0);
                        Color block = decoded.GetPixel(1, 1);
                        if (corner.A != 0)
                            failures.Add("dwebp-decoded WebP lost its alpha: the transparent corner reads A=" + corner.A);
                        if (block.A != 255 || block.R != 200 || block.G != 40 || block.B != 40)
                            failures.Add("dwebp-decoded WebP pixel (1,1) is A=" + block.A + " R=" + block.R + " G=" + block.G +
                                " B=" + block.B + ", expected opaque (200,40,40)");
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Add("WebP decode through dwebp threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(webpDir)) Directory.Delete(webpDir, true); } catch { /* best-effort cleanup */ }
            }

            // ---- 5) THE MANIFEST CANNOT REACH OUTSIDE THE BUNDLE ----
            // sprites.basePath and sprites.filePattern were joined to the bundle folder with a bare Path.Combine, so
            // an absolute or ../ value opened files anywhere the user can read (audit A0070). A full set of sprites
            // sits OUTSIDE the bundle here, so a converter that follows the manifest out succeeds, and the refusal is
            // the only thing that can fail each case.
            string escapeRoot = Path.Combine(Path.GetTempPath(), "shimeji-bundle-escape-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string bundle = Path.Combine(escapeRoot, "bundle"), outside = Path.Combine(escapeRoot, "outside");
                WriteSyntheticBundle(bundle);
                WriteSyntheticBundle(outside);
                var escapes = new[]
                {
                    new { Label = "a ../ basePath", BasePath = "../outside/sprites/", Pattern = "%04d.png" },
                    new { Label = "an absolute basePath", BasePath = Path.Combine(outside, "sprites").Replace('\\', '/'), Pattern = "%04d.png" },
                    new { Label = "a ../ filePattern", BasePath = "sprites/", Pattern = "../../outside/sprites/%04d.png" },
                };
                foreach (var escape in escapes)
                {
                    File.WriteAllText(Path.Combine(bundle, "manifest.json"), ManifestJson
                        .Replace("\"basePath\":\"sprites/\"", "\"basePath\":\"" + escape.BasePath + "\"")
                        .Replace("\"filePattern\":\"%04d.png\"", "\"filePattern\":\"" + escape.Pattern + "\""), new UTF8Encoding(false));
                    string escapeError;
                    ConversionResult escaped = BundleConverter.ConvertBundle(bundle, "Escape Skin", out escapeError);
                    if (escaped != null || escapeError == null || escapeError.IndexOf("resolves outside the bundle", StringComparison.Ordinal) < 0)
                        failures.Add("bundle containment: " + escape.Label + " was followed outside the bundle (converted="
                            + (escaped != null) + ", error=" + (escapeError ?? "(none)") + ")");
                }
                // WITNESS: the same bundle under its own manifest converts, so each refusal above is about the path.
                File.WriteAllText(Path.Combine(bundle, "manifest.json"), ManifestJson, new UTF8Encoding(false));
                string ownError;
                if (BundleConverter.ConvertBundle(bundle, "Escape Skin", out ownError) == null)
                    failures.Add("WITNESS: bundle containment: the escape fixture's own manifest did not convert: " + ownError);
                // A UNC basePath never names a share: leading separators are bundle-relative, so it stays under the
                // bundle (nothing here touches the network: the path is only resolved, never opened).
                string uncDir, uncError;
                if (BundleConverter.TryResolveSpritesDir(bundle, "//unreachable.invalid/share/sprites/", out uncDir, out uncError)
                    && !uncDir.StartsWith(Path.GetFullPath(bundle) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    failures.Add("bundle containment: a UNC basePath resolved to '" + uncDir + "', outside the bundle");

                // A LINK INSIDE THE BUNDLE IS NOT THE BUNDLE (N-bd-converter-1-01). Both paths below are contained by
                // their text, and each reaches the outside sprite set through a junction (or a symbolic link where one
                // can be made): the bundle's own sprites folder, and a folder below a real sprites folder that the
                // filePattern names. Without the segment walk both convert from the outside set.
                string viaFolder = Path.Combine(escapeRoot, "via-folder"), viaPattern = Path.Combine(escapeRoot, "via-pattern");
                Directory.CreateDirectory(viaFolder);
                Directory.CreateDirectory(Path.Combine(viaPattern, "sprites"));
                foreach (string linked in new[] { viaFolder, viaPattern })
                {
                    File.WriteAllText(Path.Combine(linked, "animation.json"), AnimationJson, new UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(linked, "manifest.json"), linked == viaFolder ? ManifestJson
                        : ManifestJson.Replace("\"filePattern\":\"%04d.png\"", "\"filePattern\":\"sub/%04d.png\""), new UTF8Encoding(false));
                }
                var links = new[]
                {
                    new { Label = "a sprites folder that is a link", Bundle = viaFolder, Link = Path.Combine(viaFolder, "sprites") },
                    new { Label = "a filePattern folder that is a link", Bundle = viaPattern, Link = Path.Combine(viaPattern, "sprites", "sub") },
                };
                foreach (var link in links)
                {
                    if (!TryMakeDirectoryLink(link.Link, Path.Combine(outside, "sprites")))
                    {
                        // Said on every run where it happens, never skipped in silence: the refusal is untested here.
                        degraded.Add("DEGRADED: bundle containment: " + link.Label + " could not be made (no symbolic link or junction), so the link refusal is not exercised");
                        continue;
                    }
                    try
                    {
                        string linkError;
                        ConversionResult followed = BundleConverter.ConvertBundle(link.Bundle, "Link Skin", out linkError);
                        if (followed != null || linkError == null || linkError.IndexOf("junction or symbolic link", StringComparison.Ordinal) < 0)
                            failures.Add("bundle containment: " + link.Label + " was followed outside the bundle (converted="
                                + (followed != null) + ", error=" + (linkError ?? "(none)") + ")");
                    }
                    finally { try { Directory.Delete(link.Link); } catch { /* best-effort: the recursive delete below removes it too */ } }
                }
            }
            catch (Exception ex)
            {
                failures.Add("bundle containment fixture threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(escapeRoot)) Directory.Delete(escapeRoot, true); } catch { /* best-effort cleanup */ }
            }

            // ---- 6) AN AIR OR USER ANIMATION THAT IS NEITHER A FALL NOR A DRAG IS NOT A FLOOR SPOKE ----
            // Such an animation (a USER fling, an AIR pose) was lowered to a border-less, class-less Animate action
            // that the classifier graded Group1 and PetEmitter.IsFloorAction admitted, so a mid-air or reaction pose
            // played standing on the floor. Decision 121 (N-audit-1106-155): it is listed as not attempted, with the
            // classifier's reason, and no animation of the pet carries it. The four base animations ride along as the
            // WITNESS that the rule is about the type and subtype: the AIR FALL and USER DRAG still become the magic
            // fall and drag animations, and the GROUND stand and walk are still floor spokes.
            string airUserDir = Path.Combine(Path.GetTempPath(), "shimeji-bundle-airuser-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string airUserJson = AnimationJson.Replace("\"frames\":[{\"sprite\":5,\"durationTicks\":8}]}",
                    "\"frames\":[{\"sprite\":5,\"durationTicks\":8}]}," +
                    "{\"key\":\"fling\",\"type\":\"USER\",\"subtype\":\"FLING\",\"loop\":\"ONESHOT\",\"direction\":\"ANY\"," +
                      "\"frames\":[{\"sprite\":4,\"dx\":6,\"dy\":-4,\"durationTicks\":6}]}," +
                    "{\"key\":\"hover\",\"type\":\"AIR\",\"subtype\":\"FLOAT\",\"loop\":\"LOOP\",\"direction\":\"ANY\"," +
                      "\"frames\":[{\"sprite\":3,\"durationTicks\":6}]}");
                BundleInfo airUserInfo;
                ShimejiConfig airUser = BundleParser.ParseJson(ManifestJson, airUserJson, out airUserInfo);
                if (airUser.Actions.Count != 6)
                    failures.Add("air/user: the fixture parsed to " + airUser.Actions.Count + " actions, expected 6 (did the JSON splice miss?)");
                foreach (string key in new[] { "fling", "hover" })
                {
                    ShimejiAction a = ByName(airUser, key);
                    if (a == null) { failures.Add("air/user: action '" + key + "' missing"); continue; }
                    if (a.Group != FidelityGroup.Group2 || a.Reason == null || a.Reason.IndexOf("not attempted", StringComparison.Ordinal) < 0)
                        failures.Add("air/user: '" + key + "' (" + (a.BorderType ?? "<no border>") + ") classified " + a.Group
                            + " (" + a.Reason + "), expected Group2 with a 'not attempted' reason");
                    if (PetEmitter.IsFloorAction(a))
                        failures.Add("air/user: PetEmitter.IsFloorAction admits '" + key + "' as a floor spoke");
                }
                CheckAction(failures, ByName(airUser, "fall"), "fall", "Animate", "Fall", null);
                CheckAction(failures, ByName(airUser, "drag"), "drag", "Animate", "Dragged", null);

                WriteSyntheticBundle(airUserDir);
                File.WriteAllText(Path.Combine(airUserDir, "animation.json"), airUserJson, new UTF8Encoding(false));
                string airUserError;
                ConversionResult converted = BundleConverter.ConvertBundle(airUserDir, "Air User Skin", out airUserError);
                if (converted == null || !converted.Accepted)
                    failures.Add("air/user: the bundle did not convert to an accepted pet: "
                        + (converted == null ? airUserError : converted.Error));
                else
                {
                    foreach (string key in new[] { "fling", "hover" })
                    {
                        if (AnimationNamed(converted, key) != null)
                            failures.Add("air/user: the pet carries an animation named '" + key + "'; it played on the floor");
                        string note = converted.Residue.Notes.FirstOrDefault(n => n.StartsWith("These animations are not attempted:", StringComparison.Ordinal)
                            && n.IndexOf(key + " (a bundle ", StringComparison.Ordinal) >= 0);
                        if (note == null)
                            failures.Add("air/user: no 'not attempted' note names '" + key + "' with the classifier's reason");
                    }
                    // WITNESS: the same pet still carries its floor spokes and the magic fall and drag (the walk may
                    // be emitted under the locomotion name "walk", as part 4 reads it).
                    foreach (string kept in new[] { "stand", "fall", "drag" })
                        if (AnimationNamed(converted, kept) == null)
                            failures.Add("WITNESS: air/user: the pet lost '" + kept + "'");
                    if (AnimationNamed(converted, "walk") == null && AnimationNamed(converted, "walk_left") == null)
                        failures.Add("WITNESS: air/user: the pet lost its walk");
                }
            }
            catch (Exception ex)
            {
                failures.Add("air/user fixture threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(airUserDir)) Directory.Delete(airUserDir, true); } catch { /* best-effort cleanup */ }
            }

            // ---- 7) THE TWO JSON FILES ARE THE BUNDLE'S OWN (N-bd-w4-converter-1-02) ----
            // manifest.json and animation.json were read through a bare Path.Combine, so a FILE symbolic link with
            // either name read a JSON file outside the bundle. That file link is the threat, and making one needs the
            // symbolic-link privilege or Developer Mode: where this account has neither, its leg is DEGRADED on every
            // run with the reason, never skipped in silence. A junction needs no privilege but can only be a folder,
            // so the old code took one for a missing file ("No manifest.json under") instead of following it. It is
            // here because it reaches the same reparse walk on both names on every machine: the file link proves the
            // walk stops the threat, the junction proves Parse runs the walk at all.
            string fileLinkRoot = Path.Combine(Path.GetTempPath(), "shimeji-bundle-filelink-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string bundle = Path.Combine(fileLinkRoot, "bundle"), outside = Path.Combine(fileLinkRoot, "outside");
                WriteSyntheticBundle(bundle);
                WriteSyntheticBundle(outside);
                foreach (string name in new[] { "manifest.json", "animation.json" })
                {
                    string own = Path.Combine(bundle, name);
                    string ownText = File.ReadAllText(own);
                    File.Delete(own);
                    try
                    {
                        // The file link: the threat itself, followed through the whole conversion.
                        string fileLinkWhy = null;
                        try { File.CreateSymbolicLink(own, Path.Combine(outside, name)); }
                        catch (Exception ex) { fileLinkWhy = ex.GetType().Name + ": " + ex.Message; }
                        if (fileLinkWhy != null)
                            degraded.Add("DEGRADED: bundle file links: " + name + " could not be made a file symbolic link, so the "
                                + "file-link refusal is not exercised (the junction leg still is; Developer Mode or the symbolic-link "
                                + "privilege enables it): " + fileLinkWhy);
                        else
                        {
                            string linkError;
                            ConversionResult followed = BundleConverter.ConvertBundle(bundle, "File Link Skin", out linkError);
                            if (followed != null || linkError == null || linkError.IndexOf(name + " refused", StringComparison.Ordinal) < 0
                                || linkError.IndexOf("junction or symbolic link", StringComparison.Ordinal) < 0)
                                failures.Add("bundle file links: " + name + " as a file symbolic link was read outside the bundle (converted="
                                    + (followed != null) + ", error=" + (linkError ?? "(none)") + ")");
                            File.Delete(own);
                        }
                        // The junction: the same walk, reachable without any privilege.
                        if (!TryMakeDirectoryLink(own, outside))
                            degraded.Add("DEGRADED: bundle file links: " + name + " could not be made a junction (no symbolic link or "
                                + "junction), so the walk on the JSON files is not exercised");
                        else
                        {
                            string parseError = null;
                            try { BundleInfo linkedInfo; BundleParser.Parse(bundle, out linkedInfo); }
                            catch (Exception ex) { parseError = ex.Message; }
                            if (parseError == null || parseError.IndexOf(name + " refused", StringComparison.Ordinal) < 0
                                || parseError.IndexOf("junction or symbolic link", StringComparison.Ordinal) < 0)
                                failures.Add("bundle file links: " + name + " as a junction was not refused as a link (error="
                                    + (parseError ?? "(none)") + ")");
                            Directory.Delete(own);
                        }
                    }
                    finally
                    {
                        // Whatever a failed step left at the name (a link, or nothing) gives way to the bundle's own file.
                        try { if (Directory.Exists(own)) Directory.Delete(own); } catch { /* best-effort: the real file is written next */ }
                        try { if (File.Exists(own)) File.Delete(own); } catch { /* best-effort: the real file is written next */ }
                        File.WriteAllText(own, ownText, new UTF8Encoding(false));
                    }
                }
                // WITNESS: the same bundle with its own two files parses, so each refusal above is about the link.
                try { BundleInfo ownInfo; BundleParser.Parse(bundle, out ownInfo); }
                catch (Exception ex) { failures.Add("WITNESS: bundle file links: the fixture's own two files did not parse -- " + ex.Message); }
            }
            catch (Exception ex)
            {
                failures.Add("bundle file links fixture threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(fileLinkRoot)) Directory.Delete(fileLinkRoot, true); } catch { /* best-effort cleanup */ }
            }

            CheckDecodeBudget(failures);
            CheckUnsizedWebP(failures);
            CheckDecodeBoundaries(failures);
            CheckDuplicateKeyEarly(failures);

            var sb = new StringBuilder();
            sb.AppendLine("bundle self-test: manifest.json + animation.json -> ShimejiConfig -> accepted pet; one WebP through dwebp");
            foreach (string d in degraded) sb.AppendLine("  " + d);
            if (failures.Count == 0)
            {
                sb.Append("  mapping correct (Type/Class/border, dx/dy velocity, bottom-centre anchor, Fall->Class Fall); " +
                          "WIC-decoded PNG sprites composited to an accepted alpha pet; a 4x4 WebP decoded through dwebp with its alpha intact");
                detail = sb.ToString();
                return true;
            }
            foreach (string f in failures) sb.AppendLine("  FAIL " + f);
            detail = sb.ToString();
            return false;
        }

        // ---- 8) THE BUNDLE LOADER CHECKS THE REMAINING COMBINED BUDGET BEFORE IT DECODES (N-tick-decode-pixel-budget-01) ----
        // The compositor's combined budget (SpriteSheetBuilder.MaximumDecodedFramePixels) was checked only after each
        // load, and the bundle loader had no size check of its own, so the sprite that crossed the budget was decoded in
        // full first (a 16383-square WebP is about 256 Mi pixels, all of it under the cap). Every image below is
        // admissible on its own; under the lowered budget the first two fit and the third crosses what is left. It must
        // be refused by name UNDECODED: for a WebP, dwebp is never started for it; for dwebp's own PAM, the payload is
        // never buffered; for an image WIC reads, its pixels are never copied. A per-image guard passes all three
        // fixtures: no image is over any limit on its own. The WebP and WIC cases go through ConvertBundle, so a
        // converter that hands the compositor the plain loader fails them too.
        private static void CheckDecodeBudget(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "shimeji-decode-budget-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                string error;

                // Through BundleConverter.ConvertBundle, the way a bundle is converted: the synthetic bundle with its six
                // sprites as the 4 x 4 WebP above (16 pixels each). The compositor loads /0000 and /0001 (32 pixels) and
                // /0002 crosses what a budget of 40 has left (8).
                string webpBundle = Path.Combine(root, "webp-bundle");
                WriteSyntheticWebPBundle(webpBundle);
                int launches = WebPLoader.DwebpLaunches, payloads = WebPLoader.PamPayloads;
                ConversionResult converted = BundleConverter.ConvertBundle(webpBundle, null, 40, out error);
                if (converted != null || error == null
                    || !error.Contains("sprite '/0002.webp' would exceed the combined decoded sprite limit of 40 pixels (32 already loaded, 16 in this sprite)")
                    || WebPLoader.DwebpLaunches - launches != 2 || WebPLoader.PamPayloads - payloads != 2)
                    failures.Add("BUNDLE_DECODE_BUDGET: the WebP that crosses the remaining budget was decoded or not refused by name ("
                        + (WebPLoader.DwebpLaunches - launches) + " dwebp launches; " + (error ?? "converted") + ")");

                // At the limit all three fit: the check is the remaining budget, not a tighter one.
                string webp = Path.Combine(root, "webp");
                Directory.CreateDirectory(webp);
                var poses = new List<ShimejiPose>();
                foreach (string name in new[] { "a", "b", "c" })
                {
                    File.WriteAllBytes(Path.Combine(webp, name + ".webp"), TinyWebPWithAlpha);
                    poses.Add(new ShimejiPose { Image = "/" + name + ".webp", AnchorX = 2, AnchorY = 4 });
                }
                SpriteSheet sheet;
                if (!SpriteSheetBuilder.Build(poses, WebPLoader.ForDirectoryWithin(webp), true, 48, out sheet, out error))
                    failures.Add("BUNDLE_DECODE_BOUNDARY: three 16-pixel WebP sprites were refused at a budget of 48 (" + error + ")");

                // The same bundle with its PNG sprites, which WIC reads: 32 x 40 (1,280 pixels) each. A budget of 2,561 holds
                // /0000 and /0001 (2,560) and /0002 crosses what is left (1).
                string pngBundle = Path.Combine(root, "png-bundle");
                WriteSyntheticBundle(pngBundle);
                int wic = WebPLoader.WicDecodes;
                converted = BundleConverter.ConvertBundle(pngBundle, null, 2561, out error);
                if (converted != null || error == null
                    || !error.Contains("sprite '/0002.png' would exceed the combined decoded sprite limit of 2561 pixels (2560 already loaded, 1280 in this sprite)")
                    || WebPLoader.WicDecodes - wic != 2)
                    failures.Add("BUNDLE_WIC_BUDGET: the WIC image that crosses the remaining budget was decoded or not refused by name ("
                        + (WebPLoader.WicDecodes - wic) + " WIC decodes; " + (error ?? "converted") + ")");

                // dwebp's PAM on its own: a header declaring 1024 x 1024 (1,048,576 pixels) ahead of its whole 4 MiB payload,
                // read the way DwebpToPam reads dwebp's stdout. One pixel short of the declared size, it is refused while the
                // buffer holds no more than the header bound; at the declared size, it is copied whole.
                byte[] header = Encoding.ASCII.GetBytes("P7\nWIDTH 1024\nHEIGHT 1024\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n");
                var pam = new byte[header.Length + 1024 * 1024 * 4];
                Buffer.BlockCopy(header, 0, pam, 0, header.Length);
                var refusedCopy = new MemoryStream();
                bool pamRefused = false;
                payloads = WebPLoader.PamPayloads;
                try { WebPLoader.CopyPamWithinAsync(new MemoryStream(pam), refusedCopy, 1024 * 1024 - 1, "budget.webp").GetAwaiter().GetResult(); }
                catch (SpritePixelBudgetException over) { pamRefused = over.Pixels == 1024 * 1024; }
                if (!pamRefused || refusedCopy.Length > WebPLoader.MaxPamHeaderBytes || WebPLoader.PamPayloads != payloads)
                    failures.Add("BUNDLE_PAM_BUDGET: dwebp's PAM past the remaining budget was buffered or not refused by its header ("
                        + refusedCopy.Length + " bytes buffered)");
                var wholeCopy = new MemoryStream();
                WebPLoader.CopyPamWithinAsync(new MemoryStream(pam), wholeCopy, 1024 * 1024, "budget.webp").GetAwaiter().GetResult();
                if (wholeCopy.Length != pam.Length)
                    failures.Add("BUNDLE_PAM_BOUNDARY: a PAM at the remaining budget was not copied whole (" + wholeCopy.Length + " of " + pam.Length + " bytes)");
            }
            catch (Exception ex)
            {
                failures.Add("bundle decode budget fixture threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { /* best-effort cleanup */ }
            }
        }

        private static bool RunCase(string name, out string detail)
        {
            var failures = new List<string>();
            if (name == "webp-unsized-admission") CheckUnsizedWebP(failures);
            else if (name == "decode-boundaries") CheckDecodeBoundaries(failures);
            else if (name == "duplicate-early") CheckDuplicateKeyEarly(failures);
            else
            {
                detail = "bundle self-test unknown case: " + name;
                return false;
            }
            var sb = new StringBuilder("bundle self-test: case " + name + Environment.NewLine);
            foreach (string f in failures) sb.AppendLine("  FAIL " + f);
            if (failures.Count == 0) sb.Append("  bundle PASS " + name);
            detail = sb.ToString().TrimEnd();
            return failures.Count == 0;
        }

        // ---- 9) A WEBP WHOSE SIZE THE CONTAINER READER CANNOT GIVE (N-tick-decode-predecode-residual-01 (4)) ----
        // dwebp decodes a bare VP8L bitstream, the committed 4 x 4 WebP with its 20-byte RIFF and chunk header taken off, and
        // TryReadWebPSize reads no size from it. Under a small budget (15, under its 16 pixels) it must be refused by name
        // with no dwebp launch: the PAM guard would refuse it too, but only from inside a running dwebp, so the launch count
        // is its own assertion. Under an ample budget (the compositor's own) the same file decodes at its actual 4 x 4 with
        // its alpha, and the ordinary RIFF WebP still decodes at exactly its 16 pixels.
        private static void CheckUnsizedWebP(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "shimeji-unsized-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllBytes(Path.Combine(root, "bare.webp"), TinyWebPWithAlpha.Skip(20).ToArray());
                File.WriteAllBytes(Path.Combine(root, "sized.webp"), TinyWebPWithAlpha);
                int width, height;
                if (WebPLoader.TryReadWebPSize(Path.Combine(root, "bare.webp"), out width, out height))
                    failures.Add("WITNESS: BUNDLE_WEBP_UNSIZED: the bare bitstream was sized by the container reader (" + width + "x" + height + ")");
                Func<string, long, Bitmap> load = WebPLoader.ForDirectoryWithin(root);

                int launches = WebPLoader.DwebpLaunches;
                string refusal = null;
                try { using (load("/bare.webp", 15)) { } }
                catch (SpritePixelBudgetException over) { refusal = over.Message; }
                int started = WebPLoader.DwebpLaunches - launches;
                if (started != 0)
                    failures.Add("BUNDLE_WEBP_UNSIZED_LAUNCH: dwebp was started for a WebP whose size cannot be read, under a budget it does not fit ("
                        + started + " dwebp launches; " + (refusal ?? "decoded") + ")");
                if (refusal == null || !refusal.StartsWith("sprite 'bare.webp' ", StringComparison.Ordinal))
                    failures.Add("BUNDLE_WEBP_UNSIZED_BUDGET: a WebP whose size cannot be read was not refused by name under a small budget ("
                        + (refusal ?? "decoded") + ")");

                // Through the compositor, the refusal names the bound it was held to, not a size the sprite may not have.
                SpriteSheet sheet;
                string error;
                launches = WebPLoader.DwebpLaunches;
                bool built = SpriteSheetBuilder.Build(new List<ShimejiPose> { new ShimejiPose { Image = "/bare.webp", AnchorX = 2, AnchorY = 4 } },
                    load, true, 15, out sheet, out error);
                if (built || WebPLoader.DwebpLaunches != launches || error == null || !error.StartsWith("sprite '/bare.webp' has no size that can be read before it is decoded, "
                        + "and the combined decoded sprite limit of 15 pixels has 15 left (0 already loaded), under the "
                        + WebPLoader.LargestDecodablePixels + " pixels it could decode to, so it was not decoded.", StringComparison.Ordinal))
                    failures.Add("BUNDLE_WEBP_UNSIZED_MESSAGE: the compositor's refusal of a WebP whose size cannot be read did not name the bound it was held to ("
                        + (error ?? "built") + ")");

                launches = WebPLoader.DwebpLaunches;
                string decoded = Describe(load, "/bare.webp", SpriteSheetBuilder.MaximumDecodedFramePixels);
                if (decoded != "4x4 corner alpha 0 block alpha 255" || WebPLoader.DwebpLaunches - launches != 1)
                    failures.Add("BUNDLE_WEBP_UNSIZED_DECODE: a WebP whose size cannot be read did not decode at its own size under an ample budget ("
                        + decoded + "; " + (WebPLoader.DwebpLaunches - launches) + " dwebp launches)");

                decoded = Describe(load, "/sized.webp", 16);
                if (decoded != "4x4 corner alpha 0 block alpha 255")
                    failures.Add("BUNDLE_WEBP_UNSIZED_CONTROL: an ordinary WebP at exactly the remaining budget did not decode (" + decoded + ")");
            }
            catch (Exception ex)
            {
                failures.Add("bundle unsized WebP fixture threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { /* best-effort cleanup */ }
            }
        }

        private static string Describe(Func<string, long, Bitmap> load, string image, long maximumPixels)
        {
            try
            {
                using (Bitmap bmp = load(image, maximumPixels))
                    return bmp.Width + "x" + bmp.Height + " corner alpha " + bmp.GetPixel(0, 0).A + " block alpha " + bmp.GetPixel(1, 1).A;
            }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        }

        // ---- 10) EACH BUNDLE BUDGET CHECK ADMITS EXACTLY WHAT IS LEFT (N-tick-decode-budget-boundary-01) ----
        // Through the compositor and the bundle loader, as ConvertBundle composites: three sprites whose pixels fill the
        // combined budget exactly, so the third meets a remaining budget equal to its own size at every check on its route.
        // A WebP passes the container check and then dwebp's PAM check; a PNG passes the WIC frame check. An over-strict
        // comparison at one site refuses the third sprite at that site, and the counters say which: refused before dwebp
        // started is the container check, refused after dwebp started and before its payload was read is the PAM check,
        // and refused before WIC copied its pixels is the WIC check.
        private static void CheckDecodeBoundaries(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "shimeji-boundary-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                var webpPoses = new List<ShimejiPose>();
                var pngPoses = new List<ShimejiPose>();
                foreach (string name in new[] { "a", "b", "c" })
                {
                    File.WriteAllBytes(Path.Combine(root, name + ".webp"), TinyWebPWithAlpha);
                    webpPoses.Add(new ShimejiPose { Image = "/" + name + ".webp", AnchorX = 2, AnchorY = 4 });
                    WritePng(Path.Combine(root, name + ".png"), Color.FromArgb(255, 40, 200, 40), SpriteH);
                    pngPoses.Add(new ShimejiPose { Image = "/" + name + ".png", AnchorX = SpriteW / 2, AnchorY = SpriteH });
                }
                SpriteSheet sheet;
                string error;

                int launches = WebPLoader.DwebpLaunches, payloads = WebPLoader.PamPayloads;
                bool built = SpriteSheetBuilder.Build(webpPoses, WebPLoader.ForDirectoryWithin(root), true, 3 * 16, out sheet, out error);
                int started = WebPLoader.DwebpLaunches - launches, copied = WebPLoader.PamPayloads - payloads;
                if (!built && started == 2)
                    failures.Add("WEBP_DECODE_BOUNDARY: the WebP container check refused a sprite at exactly the remaining budget (" + error + ")");
                else if (!built && started == 3 && copied == 2)
                    failures.Add("PAM_DECODE_BOUNDARY: dwebp's PAM check refused a sprite at exactly the remaining budget (" + error + ")");
                else if (!built || started != 3 || copied != 3)
                    failures.Add("DECODE_BOUNDARY_WEBP: three WebP sprites exactly filling the budget were not all decoded (" + started
                        + " dwebp launches, " + copied + " payloads; " + (error ?? "built") + ")");

                int wic = WebPLoader.WicDecodes;
                built = SpriteSheetBuilder.Build(pngPoses, WebPLoader.ForDirectoryWithin(root), true, 3L * SpriteW * SpriteH, out sheet, out error);
                int read = WebPLoader.WicDecodes - wic;
                if (!built && read == 2)
                    failures.Add("WIC_DECODE_BOUNDARY: the WIC frame check refused a sprite at exactly the remaining budget (" + error + ")");
                else if (!built || read != 3)
                    failures.Add("DECODE_BOUNDARY_WIC: three PNG sprites exactly filling the budget were not all decoded (" + read
                        + " WIC decodes; " + (error ?? "built") + ")");
            }
            catch (Exception ex)
            {
                failures.Add("bundle decode boundary fixture threw -- " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { /* best-effort cleanup */ }
            }
        }

        // ---- 11) TWO ANIMATION KEYS OF ONE NAME ARE REFUSED BEFORE ANY SPRITE IS LOADED (N-converter-duplicate-action-early-01) ----
        // Through ConvertBundle: the synthetic PNG bundle with walk_left renamed to a second "stand" is refused with the
        // emitter's wording once parsing ends, before the sprite loader is entered at all (WebPLoader.LoaderEntries, counted
        // before a name is resolved or a file touched, so a header read counts too; round 2 of Codex H's cold read: WIC
        // copies and dwebp launches alone would miss one). The unique-key bundle is the control: it enters the loader, decodes
        // its sprites and converts. BUNDLE_DUPLICATE_KEY in the whole suite goes through ConvertBundle too and so now meets
        // this early check; the emitter's own refusal is guarded by EmitterSelfTest, which calls PetEmitter.Emit directly.
        private static void CheckDuplicateKeyEarly(List<string> failures)
        {
            string root = Path.Combine(Path.GetTempPath(), "shimeji-duplicate-early-" + Guid.NewGuid().ToString("N"));
            try
            {
                string duplicateDir = Path.Combine(root, "duplicate"), uniqueDir = Path.Combine(root, "unique");
                WriteDuplicateKeyFixture(duplicateDir);
                WriteSyntheticBundle(uniqueDir);
                string error;
                int entries = WebPLoader.LoaderEntries, wic = WebPLoader.WicDecodes, launches = WebPLoader.DwebpLaunches;
                ConversionResult duplicate = BundleConverter.ConvertBundle(duplicateDir, "Duplicate", out error);
                int entered = WebPLoader.LoaderEntries - entries;
                int decoded = (WebPLoader.WicDecodes - wic) + (WebPLoader.DwebpLaunches - launches);
                if (duplicate != null || error != "Duplicate action name 'stand'. Give each top-level action its own name." || entered != 0 || decoded != 0)
                    failures.Add("BUNDLE_DUPLICATE_EARLY: two animation keys named stand were not refused by name before the sprite loader was entered ("
                        + entered + " loader entries, " + decoded + " sprite decodes; " + (error ?? "converted") + ")");

                entries = WebPLoader.LoaderEntries;
                wic = WebPLoader.WicDecodes;
                ConversionResult unique = BundleConverter.ConvertBundle(uniqueDir, "Unique", out error);
                int uniqueEntered = WebPLoader.LoaderEntries - entries;
                int uniqueDecodes = WebPLoader.WicDecodes - wic;
                if (unique == null || !unique.Accepted || uniqueEntered == 0 || uniqueDecodes == 0)
                    failures.Add("BUNDLE_DUPLICATE_CONTROL: the same bundle with unique keys did not enter the sprite loader, decode its sprites and convert ("
                        + uniqueEntered + " loader entries, " + uniqueDecodes + " WIC decodes; "
                        + (unique == null ? error : unique.Accepted ? "accepted" : "not accepted: " + unique.Error) + ")");
            }
            catch (Exception ex)
            {
                failures.Add("bundle duplicate-early fixture threw -- " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { /* best-effort cleanup */ }
            }
        }

        /// <summary>A directory link at <paramref name="link"/> to <paramref name="target"/>: a symbolic link where this
        /// account may make one, else a junction, which needs no privilege. The same two steps as the host's
        /// ShimejiWindowSelfTest.TryMakeDirectoryLink; false when neither could be made.</summary>
        private static bool TryMakeDirectoryLink(string link, string target)
        {
            try
            {
                Directory.CreateSymbolicLink(link, target);
                return true;
            }
            catch (Exception) { }
            try
            {
                // cmd.exe by its full path: a bare name is searched for in the current directory ahead of System32.
                var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/c mklink /J \"" + link + "\" \"" + target + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                };
                // mklink's message is not read, so it is not redirected: a synchronous read would wait for cmd to exit
                // and leave the 5-second bound unreachable.
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
                    p.WaitForExit(5000);
                return Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static ShimejiAction ByName(ShimejiConfig config, string name)
        {
            return config.Actions.FirstOrDefault(a => a != null && string.Equals(a.Name, name, StringComparison.Ordinal));
        }

        private static void CheckAction(List<string> failures, ShimejiAction a, string name, string type, string cls, string border)
        {
            if (a == null) { failures.Add("action '" + name + "' missing"); return; }
            if (a.Type != type) failures.Add(name + " Type=" + (a.Type ?? "<null>") + ", expected " + type);
            if (a.Class != cls) failures.Add(name + " Class=" + (a.Class ?? "<null>") + ", expected " + (cls ?? "<null>"));
            if (a.BorderType != border) failures.Add(name + " BorderType=" + (a.BorderType ?? "<null>") + ", expected " + (border ?? "<null>"));
        }

        private static XmlData.AnimationNode AnimationNamed(ConversionResult r, string name)
        {
            if (r == null || r.Root == null || r.Root.Animations == null || r.Root.Animations.Animation == null) return null;
            foreach (XmlData.AnimationNode a in r.Root.Animations.Animation)
                if (a != null && string.Equals(a.Name, name, StringComparison.Ordinal)) return a;
            return null;
        }

        /// <summary>The lowest row WITHIN the tile that carries a pixel with alpha, or -1 for a blank tile.
        /// Where a sprite's feet landed, in other words.</summary>
        private static int LowestPaintedRow(Bitmap sheet, int tilesX, int cellW, int cellH, int tile)
        {
            int x0 = (tile % tilesX) * cellW;
            int y0 = (tile / tilesX) * cellH;
            for (int row = cellH - 1; row >= 0; row--)
            {
                int y = y0 + row;
                if (y >= sheet.Height) continue;
                for (int x = x0; x < x0 + cellW && x < sheet.Width; x++)
                    if (sheet.GetPixel(x, y).A != 0) return row;
            }
            return -1;
        }

        /// <summary>Write the synthetic bundle. <paramref name="heights"/>, when given, overrides each sprite's
        /// pixel height while the manifest keeps declaring <see cref="SpriteH"/>: the mixed-size case.</summary>
        private static void WriteSyntheticBundle(string dir, int[] heights = null, string animation = AnimationJson)
        {
            string spritesDir = Path.Combine(dir, "sprites");
            Directory.CreateDirectory(spritesDir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), ManifestJson, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "animation.json"), animation, new UTF8Encoding(false));

            Color[] colours =
            {
                Color.FromArgb(255, 200, 40, 40), Color.FromArgb(255, 40, 200, 40),
                Color.FromArgb(255, 40, 40, 200), Color.FromArgb(255, 200, 200, 40),
                Color.FromArgb(255, 200, 40, 200), Color.FromArgb(255, 40, 200, 200),
            };
            for (int i = 0; i < colours.Length; i++)
                WritePng(Path.Combine(spritesDir, string.Format("{0:D4}.png", i)), colours[i],
                    heights != null && i < heights.Length ? heights[i] : SpriteH);
        }

        /// <summary>The synthetic bundle with each of its six sprites as the 4 x 4 WebP above: the decode budget case.</summary>
        private static void WriteSyntheticWebPBundle(string dir)
        {
            string spritesDir = Path.Combine(dir, "sprites");
            Directory.CreateDirectory(spritesDir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"),
                ManifestJson.Replace("\"filePattern\":\"%04d.png\"", "\"filePattern\":\"%04d.webp\""), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "animation.json"), AnimationJson, new UTF8Encoding(false));
            for (int i = 0; i < 6; i++)
                File.WriteAllBytes(Path.Combine(spritesDir, string.Format("{0:D4}.webp", i)), TinyWebPWithAlpha);
        }

        /// <summary>The otherwise valid bundle used by the engine and executable refusal checks.</summary>
        public static void WriteDuplicateKeyFixture(string dir)
        {
            WriteSyntheticBundle(dir, null, AnimationJson.Replace("\"key\":\"walk_left\"", "\"key\":\"stand\""));
        }

        private static void WritePng(string path, Color colour, int height)
        {
            using (var bmp = new Bitmap(SpriteW, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.FromArgb(0, 0, 0, 0));   // a transparent border, so alpha is meaningful
                    using (var brush = new SolidBrush(colour))
                        g.FillRectangle(brush, 4, 4, SpriteW - 8, height - 8);
                }
                using (var output = File.Create(path))
                    bmp.Save(output, ImageFormat.Png);
            }
        }
    }
}
