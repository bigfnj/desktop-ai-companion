using System.Text;

namespace DesktopAICompanion
{
    internal static class PetXmlText
    {
        internal static string Decode(byte[] bytes, int count)
        {
            Encoding encoding = new UTF8Encoding(false, true);
            int offset = 0;

            if (count >= 4 &&
                bytes[0] == 0x00 && bytes[1] == 0x00 &&
                bytes[2] == 0xfe && bytes[3] == 0xff)
            {
                encoding = new UTF32Encoding(true, true, true);
                offset = 4;
            }
            else if (count >= 4 &&
                     bytes[0] == 0xff && bytes[1] == 0xfe &&
                     bytes[2] == 0x00 && bytes[3] == 0x00)
            {
                encoding = new UTF32Encoding(false, true, true);
                offset = 4;
            }
            else if (count >= 3 &&
                     bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
            {
                offset = 3;
            }
            else if (count >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff)
            {
                encoding = new UnicodeEncoding(true, true, true);
                offset = 2;
            }
            else if (count >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe)
            {
                encoding = new UnicodeEncoding(false, true, true);
                offset = 2;
            }

            return encoding.GetString(bytes, offset, count - offset);
        }
    }
}
