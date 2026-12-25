using System;
using System.Collections.Generic;

namespace Nothing;

internal static class DocumentText
{
    public static IEnumerable<string> Split(string text, int maxCharacters)
    {
        int num = 0;
        while (num < text.Length)
        {
            int end = Math.Min(num + maxCharacters, text.Length);
            if (end < text.Length)
            {
                int num2 = text.LastIndexOf('\n', end - 1, maxCharacters / 2);
                if (num2 >= 0)
                {
                    end = num2 + 1;
                }
                if (char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                {
                    end--;
                }
            }
            int num3 = num;
            yield return text.Substring(num3, end - num3);
            num = end;
        }
    }
}
