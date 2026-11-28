using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>
    /// A decoded pet sprite sheet: the base64 PNG cut into a TilesX×TilesY grid with the pet's transparency
    /// colour keyed out to alpha, so an animation's frames can be shown the way the pet actually renders them.
    /// Decoded once per analysis and cached; Frame(i) hands back a cropped, frozen tile ready to bind to an
    /// Image. All failure is swallowed into a null return — the window falls back to "no preview".
    /// </summary>
    internal sealed class PetSprite
    {
        /// <summary>One sheet: the first, or a further page of a paged sheet (feature 'pages'), cut into its own grid.</summary>
        private sealed class Sheet
        {
            public BitmapSource Bitmap;
            public int TileW, TileH, Cols, Rows;
            public int Count { get { return Cols * Rows; } }
        }

        // The first sheet, then each page in order: frame indices number on across them, as the host stages them
        // (N-shimeji-pages-thumbnails-01). Until then only the first page was cut, so a member stored on several pages
        // showed its first page's frames in the picker while preview and install drew every page.
        private readonly List<Sheet> _sheets;
        private readonly Dictionary<int, bool> _blankCache = new Dictionary<int, bool>();

        private PetSprite(List<Sheet> sheets)
        {
            _sheets = sheets;
        }

        internal static PetSprite TryDecode(string base64Png, int tilesX, int tilesY, string transparency)
        {
            return TryDecode(base64Png, tilesX, tilesY, transparency, null);
        }

        /// <summary>The first sheet and every further page. A page that does not decode ends the sheet there: the frames
        /// before it still show, the ones on it and after it are null ("no preview"), as an undecodable first sheet is.</summary>
        internal static PetSprite TryDecode(string base64Png, int tilesX, int tilesY, string transparency, IList<PetReport.SpritePage> pages)
        {
            Sheet first = DecodeSheet(base64Png, tilesX, tilesY, transparency);
            if (first == null) return null;
            var sheets = new List<Sheet> { first };
            if (pages != null)
                foreach (PetReport.SpritePage page in pages)
                {
                    Sheet next = page == null ? null : DecodeSheet(page.PngBase64, page.TilesX, page.TilesY, transparency);
                    if (next == null) break;
                    sheets.Add(next);
                }
            return new PetSprite(sheets);
        }

        private static Sheet DecodeSheet(string base64Png, int tilesX, int tilesY, string transparency)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(base64Png) || tilesX <= 0 || tilesY <= 0) return null;
                byte[] bytes = Convert.FromBase64String(base64Png.Trim());

                BitmapSource src;
                using (var ms = new MemoryStream(bytes))
                {
                    var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    src = decoder.Frames[0];
                }

                var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                BitmapSource keyed = ApplyColorKey(bgra, transparency);

                int tw = keyed.PixelWidth / tilesX;
                int th = keyed.PixelHeight / tilesY;
                if (tw <= 0 || th <= 0) return null;
                return new Sheet { Bitmap = keyed, TileW = tw, TileH = th, Cols = tilesX, Rows = tilesY };
            }
            catch { return null; }
        }

        /// <summary>Zero the alpha of every pixel matching the pet's transparency colour. Exact-match keying,
        /// like the engine — anti-aliased edges keep a faint halo, acceptable for a preview. src is already
        /// Bgra32, so its pixels are read directly rather than copied through a throwaway WriteableBitmap.</summary>
        private static BitmapSource ApplyColorKey(BitmapSource src, string transparency)
        {
            byte kr, kg, kb;
            if (!TryParseColor(transparency, out kr, out kg, out kb))
            {
                if (src.CanFreeze) src.Freeze();
                return src;
            }

            int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
            byte[] px = new byte[stride * h];
            src.CopyPixels(px, stride, 0);
            for (int i = 0; i + 3 < px.Length; i += 4)   // Bgra32: B, G, R, A
                if (px[i] == kb && px[i + 1] == kg && px[i + 2] == kr) px[i + 3] = 0;

            var outBmp = new WriteableBitmap(w, h, src.DpiX, src.DpiY, PixelFormats.Bgra32, null);
            outBmp.WritePixels(new Int32Rect(0, 0, w, h), px, stride, 0);
            outBmp.Freeze();
            return outBmp;
        }

        private static bool TryParseColor(string name, out byte r, out byte g, out byte b)
        {
            r = g = b = 0;
            if (string.IsNullOrWhiteSpace(name)) return false;
            try
            {
                System.Drawing.Color c = System.Drawing.ColorTranslator.FromHtml(name.Trim());
                r = c.R; g = c.G; b = c.B;
                return true;
            }
            catch { return false; }
        }

        /// <summary>True when frame index i renders a fully transparent tile — a blank sheet cell the pet uses
        /// to be invisible during a state (e.g. a spawn-start). Cached, since tiles repeat across animations, so
        /// repeated selections do not re-scan the same tile's pixels.</summary>
        internal bool IsBlank(int index)
        {
            bool blank;
            if (_blankCache.TryGetValue(index, out blank)) return blank;
            BitmapSource f = Frame(index);
            blank = f == null || IsAllTransparent(f);
            _blankCache[index] = blank;
            return blank;
        }

        private static bool IsAllTransparent(BitmapSource frame)
        {
            int stride = frame.PixelWidth * 4;   // cropped from the Bgra32 sheet, so 4 bytes/pixel
            byte[] px = new byte[stride * frame.PixelHeight];
            frame.CopyPixels(px, stride, 0);
            for (int i = 3; i < px.Length; i += 4)
                if (px[i] != 0) return false;
            return true;
        }

        /// <summary>The tile at frame index i (row-major over the first sheet's grid, then each page's), or null when it
        /// falls outside every sheet.</summary>
        internal BitmapSource Frame(int index)
        {
            if (index < 0) return null;
            Sheet sheet = null;
            foreach (Sheet s in _sheets)
            {
                if (index < s.Count) { sheet = s; break; }
                index -= s.Count;
            }
            if (sheet == null) return null;
            int col = index % sheet.Cols;
            int row = index / sheet.Cols;
            try
            {
                var cropped = new CroppedBitmap(sheet.Bitmap, new Int32Rect(col * sheet.TileW, row * sheet.TileH, sheet.TileW, sheet.TileH));
                cropped.Freeze();
                return cropped;
            }
            catch { return null; }
        }
    }
}
