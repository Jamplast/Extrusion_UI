using System;

namespace ExtrusionUI.Infrastructure.LineSpeed
{
    /// <summary>32-bit PLC values (%MD = two consecutive holding registers) decoded from Modbus words.</summary>
    public static class PlcWords
    {
        /// <summary>
        /// Value at <paramref name="offset"/> (and offset + 1) of <paramref name="words"/>. Delta PLCs normally put the low
        /// word first. <paramref name="isFloat"/>: IEEE-754 REAL, else signed DINT. NaN if the words are not there.
        /// </summary>
        public static double Read32(ReadOnlySpan<ushort> words, int offset, bool highWordFirst, bool isFloat)
        {
            if (offset < 0 || offset + 1 >= words.Length) return double.NaN;
            uint a = words[offset], b = words[offset + 1];
            uint bits = highWordFirst ? (a << 16) | b : (b << 16) | a;
            return isFloat ? BitConverter.Int32BitsToSingle(unchecked((int)bits)) : unchecked((int)bits);
        }
    }
}
