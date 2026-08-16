using System.Text;

namespace HyperSDK.Localization;

internal static class QtPlaceholders
{

    private const int MaxIndex = 99;

    internal static bool Present(string text)
    {
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] == '%' && char.IsAsciiDigit(text[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    internal static string ToComposite(string text)
    {
        var builder = new StringBuilder(text.Length + 8);

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (c is '{' or '}')
            {
                builder.Append(c).Append(c);
                continue;
            }

            if (c != '%' || i + 1 >= text.Length || !char.IsAsciiDigit(text[i + 1]))
            {
                builder.Append(c);
                continue;
            }

            var index = 0;
            var digits = 0;
            while (i + 1 + digits < text.Length
                   && char.IsAsciiDigit(text[i + 1 + digits])
                   && digits < 2)
            {
                index = (index * 10) + (text[i + 1 + digits] - '0');
                digits++;
            }

            if (index is < 1 or > MaxIndex)
            {
                builder.Append(c);
                continue;
            }

            builder.Append('{').Append(index - 1).Append('}');
            i += digits;
        }

        return builder.ToString();
    }
}
