using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.DualSub;

internal static partial class TranslationLanguage
{
    private static readonly HashSet<string> Danish = new(StringComparer.OrdinalIgnoreCase) {
        "jeg", "du", "han", "hun", "det", "den", "der", "dig", "mig", "sig", "ikke", "hvad",
        "hvem", "hvorfor", "hvordan", "hvor", "skal", "ville", "sagde", "godt", "meget", "noget",
        "lige", "her", "kun", "også", "altså", "med", "og", "på", "har", "havde", "din",
        "dine", "vores", "jeres", "hans", "aldrig", "snart", "undskyld", "fordi"
    };
    private static readonly HashSet<string> Vietnamese = new(StringComparer.OrdinalIgnoreCase) {
        "tôi", "bạn", "mình", "chúng", "không", "chẳng", "được", "phải", "rồi", "đang",
        "muốn", "rất", "nếu", "nhưng", "nào", "này", "nhé", "chưa", "đừng", "sao",
        "biết", "chị", "cô", "là", "của", "một", "với", "còn", "có", "thể", "sẽ",
        "đã", "đến", "đấy", "ở", "ấy", "vẫn", "nữa", "giờ", "sáu", "chờ", "hãy",
        "cùng", "như", "vì", "nói", "thế", "thì", "cho", "đó", "nên", "chỉ", "thôi"
    };
    private static readonly HashSet<string> English = new(StringComparer.OrdinalIgnoreCase) {
        "the", "you", "your", "we", "she", "they", "this", "that", "then", "just", "don't",
        "i'm", "it's", "that's", "what", "with", "from", "should", "are", "was", "will",
        "were", "can", "have", "not", "and", "but", "because", "would", "could", "when",
        "where", "there", "been", "these", "never", "thank", "thanks", "now"
    };
    private static readonly HashSet<string> OtherScandinavian = new(StringComparer.OrdinalIgnoreCase) {
        "jag", "inte", "och", "är", "också", "från", "gång", "varför", "hur", "till", "behöver",
        "här", "där", "meg", "deg", "dere", "kanskje", "ikkje", "gjøre", "gjør", "kvar",
        "siste", "tilbake", "tilgjengelig", "syk", "veldig", "lenger"
    };
    private static readonly HashSet<string> ShortDanish = new(StringComparer.OrdinalIgnoreCase) {
        "nej", "hvad", "hvorfor", "selvfølgelig", "undskyld", "farvel"
    };
    private static readonly HashSet<string> ShortVietnamese = new(StringComparer.OrdinalIgnoreCase) {
        "không", "vâng", "đúng", "chưa", "đừng"
    };

    [GeneratedRegex(@"\p{L}+(?:['’]\p{L}+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    public static bool IsClearlyWrong(string text, string language)
    {
        if (language is not ("da" or "vi")) return false;

        // Names and brief reactions often do not identify a language on their own.
        int latin = 0, other = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune)) continue;
            if (rune.Value is <= 0x024F or (>= 0x1E00 and <= 0x1EFF)) latin++;
            else other++;
        }
        if ((other >= 2 && latin == 0) || (other >= 4 && other * 2 >= latin))
            return true;

        var words = Words().Matches(text.Normalize()).Select(match => match.Value.Replace('’', '\''))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool danish = language == "da";
        if (words.Length == 1)
            return (danish ? ShortVietnamese : ShortDanish).Contains(words[0]);

        int da = words.Count(Danish.Contains);
        int vi = words.Count(Vietnamese.Contains);
        int target = danish ? da : vi;
        int competing = danish ? vi : da;
        int en = words.Count(English.Contains);
        int scandinavian = words.Count(OtherScandinavian.Contains);
        return Dominates(competing, target, words.Length) ||
            Dominates(en, target, words.Length) ||
            Dominates(scandinavian, target, words.Length);
    }

    private static bool Dominates(int other, int expected, int words) =>
        other >= 2 && other > expected && other * 4 >= words;
}
