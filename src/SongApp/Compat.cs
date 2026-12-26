using System;
using System.Collections.Generic;

namespace SongApp
{
    public static class M
    {
        public static double Clamp(double v, double lo, double hi) =>
            v < lo ? lo : v > hi ? hi : v;
        public static int Clamp(int v, int lo, int hi) =>
            v < lo ? lo : v > hi ? hi : v;
    }
}

#if NET48
namespace System
{
    public readonly struct Index
    {
        readonly int _value;
        public Index(int value, bool fromEnd = false)
        { _value = fromEnd ? ~value : value; }
        public int Value => _value < 0 ? ~_value : _value;
        public bool IsFromEnd => _value < 0;
        public int GetOffset(int length) => IsFromEnd ? length - Value : Value;
        public static implicit operator Index(int value) => new Index(value);
    }
    public readonly struct Range
    {
        public Index Start { get; }
        public Index End { get; }
        public Range(Index start, Index end) { Start = start; End = end; }
        public static Range All => new Range(new Index(0), new Index(0, true));
        public (int Offset, int Length) GetOffsetAndLength(int length)
        {
            int s = Start.GetOffset(length), e = End.GetOffset(length);
            return (s, e - s);
        }
    }
    public static class CompatExtensions
    {
        public static bool Contains(this string s, string value,
            StringComparison comparison) =>
            s.IndexOf(value, comparison) >= 0;
        public static bool TryAdd<TKey, TValue>(
            this Dictionary<TKey, TValue> d, TKey key, TValue value)
        {
            if (d.ContainsKey(key)) return false;
            d.Add(key, value); return true;
        }
        public static string[] Split(this string s, string separator,
            int count) => s.Split(new[] { separator }, count,
            StringSplitOptions.None);
    }
}
#endif
