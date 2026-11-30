using System.Globalization;
using System.Text;

namespace Myria.Server.MonoRealm.Services
{
    /// <summary>
    /// The form of a name used to decide whether it is already taken: accents removed and case
    /// folded, so "Émile", "Emile" and "EMILE" are one name (user decision 2026-11-29). Names keep
    /// their accents for display. SQLite's NOCASE only folds ASCII, so without this "Émile" and
    /// "émile" could both be registered while the realms (which compare names OrdinalIgnoreCase)
    /// treated them as the same player.
    /// Keep identical to Myria.Server.Auth's and Myria.Server.ClassicRealm's Services/NameKey.cs.
    /// </summary>
    public static class NameKey
    {
        public static string For(string name)
        {
            var decomposed = name.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
                sb.Append(ch switch
                {
                    // Letters with no decomposition into base letter + accent.
                    'ø' or 'Ø' => "O",
                    'æ' or 'Æ' => "AE",
                    'œ' or 'Œ' => "OE",
                    'ß' or 'ẞ' => "SS",
                    'ł' or 'Ł' => "L",
                    'đ' or 'Đ' or 'ð' or 'Ð' => "D",
                    'þ' or 'Þ' => "TH",
                    'ı' => "I",
                    _ => ch.ToString()
                });
            }
            return sb.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant();
        }
    }
}
