using System;
using System.Collections.Generic;

namespace PluginForRevit2022.Core
{
    internal sealed class NaturalOrder : IComparer<string>
    {
        public static NaturalOrder Instance { get; } = new NaturalOrder();

        private NaturalOrder() { }

        public int Compare(string left, string right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (string.IsNullOrEmpty(left))
                return string.IsNullOrEmpty(right) ? string.CompareOrdinal(left, right) : 1;
            if (string.IsNullOrEmpty(right)) return -1;

            int a = 0, b = 0;
            while (a < left.Length && b < right.Length)
            {
                if (IsDigit(left[a]) && IsDigit(right[b]))
                {
                    int aEnd = EndOfNumber(left, a);
                    int bEnd = EndOfNumber(right, b);
                    while (a < aEnd && left[a] == '0') a++;
                    while (b < bEnd && right[b] == '0') b++;
                    int length = (aEnd - a).CompareTo(bEnd - b);
                    if (length != 0) return length;

                    for (; a < aEnd; a++, b++)
                    {
                        int digit = left[a].CompareTo(right[b]);
                        if (digit != 0) return digit;
                    }
                    continue;
                }

                int letter = char.ToUpperInvariant(left[a++]).CompareTo(char.ToUpperInvariant(right[b++]));
                if (letter != 0) return letter;
            }

            int remaining = (left.Length - a).CompareTo(right.Length - b);
            return remaining != 0 ? remaining : string.CompareOrdinal(left, right);
        }

        private static bool IsDigit(char character) => character >= '0' && character <= '9';

        private static int EndOfNumber(string text, int index)
        {
            while (index < text.Length && IsDigit(text[index])) index++;
            return index;
        }
    }
}
