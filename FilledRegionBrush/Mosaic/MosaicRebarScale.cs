using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicRebarScale
    {
        internal sealed class Interval
        {
            public readonly decimal From, To;
            public readonly string Caption;
            public readonly int[] Diameters;
            public readonly int[] Steps;
            public int Rgb;

            public Interval(decimal from, decimal to, string caption)
            {
                From = from; To = to; Caption = caption;
                Diameters = new int[0]; Steps = new int[0];
                if (caption.Length == 0 || to <= 0) return;
                var terms = caption.Split('+').Select(s => Regex.Match(s.Trim(), @"\As([0-9]+)d([0-9]+)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
                if (terms.Any(term => !term.Success))
                    throw new InvalidDataException("Неподдерживаемая запись арматуры в шкале: " + caption);
                Steps = terms.Select(term => ParsePositive(term.Groups[1].Value)).ToArray();
                Diameters = terms.Select(term => ParsePositive(term.Groups[2].Value)).ToArray();
            }

            private static int ParsePositive(string text)
            {
                int value;
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) || value < 1)
                    throw new InvalidDataException("Шаг или диаметр арматуры в шкале указан неверно.");
                return value;
            }
        }

        public readonly string FilePath;
        public readonly int PitchMm;
        public readonly IReadOnlyList<Interval> Intervals;
        public readonly IReadOnlyList<Interval> WorkingIntervals;
        public readonly MosaicPalette Palette;
        public IReadOnlyList<MosaicPalette.Band> Bands { get { return Palette.Bands; } }
        public readonly string Identity;

        private MosaicRebarScale(string path, Interval[] intervals)
        {
            FilePath = path;
            var visible = intervals.Where(item => item.To > 0).ToArray();
            Intervals = visible;
            int first = Array.FindIndex(visible, item => item.Diameters.Length != 0);
            if (first < 0 || visible[first].Diameters.Length != 1)
                throw new InvalidDataException("В шкале нужен первый диапазон с одним фоновым армированием.");
            PitchMm = visible[first].Steps[0];
            var working = visible.Skip(first).ToArray();
            if (PitchMm > 10000 || working.SelectMany(item => item.Steps).Any(step => step != PitchMm))
                throw new InvalidDataException("Для раскладки по мозаике нужен один шаг армирования от 1 до 10 000 мм во всей шкале ЛИРА.");
            for (int i = 1; i < working.Length; i++)
            {
                int count = working[i].Diameters.Length;
                if (Math.Abs(working[i].From - working[i - 1].To) > 0.0001m ||
                    (count == 0 ? i != working.Length - 1 :
                        count < working[i - 1].Diameters.Length || count > working[i - 1].Diameters.Length + 1))
                    throw new InvalidDataException("Диапазоны шкалы должны идти подряд и последовательно добавлять слои.");
            }
            if (working[working.Length - 1].Diameters.Length != 0)
                working = working.Concat(new[] { new Interval(working.Last().To, decimal.MaxValue, "") { Rgb = 0xff7f7f } }).ToArray();
            WorkingIntervals = working;
            Palette = new MosaicPalette(working.Select((item, i) => new MosaicPalette.Band(i + 1, item.From, item.To, item.Rgb)).ToArray());
            Identity = string.Join(";", intervals.Select(item => string.Join(":", item.From.ToString(CultureInfo.InvariantCulture),
                item.To.ToString(CultureInfo.InvariantCulture), item.Caption, item.Rgb.ToString(CultureInfo.InvariantCulture))));
        }

        public static MosaicRebarScale Load(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream, Encoding.Unicode))
            {
                // The supported LIRA export starts with a 46-byte header followed by the interval count.
                if (stream.Length < 48 || reader.ReadUInt16() != 2)
                    throw new InvalidDataException("Неизвестный формат файла шкалы ЛИРА.");
                stream.Position = 46;
                int count = reader.ReadUInt16();
                if (count < 1 || count > 256) throw new InvalidDataException("Неверное число диапазонов в шкале ЛИРА.");
                var intervals = new Interval[count];
                for (int i = 0; i < count; i++)
                {
                    decimal from = ReadLimit(reader), to = ReadLimit(reader);
                    reader.ReadUInt16(); // Identifier of the interval in the LIRA legend.
                    string lower = ReadCaption(reader), upper = ReadCaption(reader);
                    if (from >= to || i != 0 && intervals[i - 1].To - from > 0.0001m)
                        throw new InvalidDataException("В файле шкалы найдены пересекающиеся или пустые диапазоны.");
                    intervals[i] = new Interval(from, to, upper);
                    if (lower.Length != 0 && i > 0 && intervals[i - 1].To > 0 && intervals[i - 1].Caption != lower)
                        throw new InvalidDataException("Подписи обеих сторон соседних диапазонов шкалы расходятся.");
                }
                if (stream.Length - stream.Position != count * 4)
                    throw new InvalidDataException("Не удалось прочитать цвета диапазонов шкалы ЛИРА.");
                foreach (var interval in intervals)
                {
                    interval.Rgb = reader.ReadByte() << 16 | reader.ReadByte() << 8 | reader.ReadByte();
                    reader.ReadByte();
                }
                return new MosaicRebarScale(path, intervals);
            }
        }

        private static decimal ReadLimit(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            if (float.IsInfinity(value) || float.IsNaN(value) || Math.Abs(value) > 1e12)
                throw new InvalidDataException("Неверная граница диапазона в файле шкалы ЛИРА.");
            return Math.Round((decimal)value, 6);
        }

        private static string ReadCaption(BinaryReader reader)
        {
            if (reader.ReadByte() != 0xff || reader.ReadUInt16() != 0xfffe)
                throw new InvalidDataException("Неизвестная кодировка подписей шкалы ЛИРА.");
            int count = reader.ReadByte();
            if (count == 0xff) count = reader.ReadUInt16();
            if (count > 8192) throw new InvalidDataException("Слишком длинная подпись в шкале ЛИРА.");
            var bytes = reader.ReadBytes(count * 2);
            if (bytes.Length != count * 2) throw new EndOfStreamException("Неполная подпись в файле шкалы ЛИРА.");
            return Encoding.Unicode.GetString(bytes).Trim();
        }
    }
}
