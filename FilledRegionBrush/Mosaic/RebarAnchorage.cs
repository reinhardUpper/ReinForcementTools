using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FilledRegionBrush.Mosaic
{
    internal static class RebarAnchorage
    {
        // Rbt, MPa, heavy concrete. SP 63.13330.2018, table 6.8.
        private static readonly Dictionary<decimal, decimal> ConcreteResistance = new Dictionary<decimal, decimal>
        {
            { 3.5m, .26m }, { 5, .37m }, { 7.5m, .48m }, { 10, .56m }, { 12.5m, .66m },
            { 15, .75m }, { 20, .90m }, { 25, 1.05m }, { 30, 1.15m },
            { 35, 1.30m }, { 40, 1.40m }, { 45, 1.50m }, { 50, 1.60m }, { 55, 1.70m },
            { 60, 1.80m }, { 70, 1.90m }, { 80, 2.10m },
            { 90, 2.15m }, { 100, 2.20m }
        };

        public static decimal? ConcreteClass(string material)
        {
            var match = Regex.Match(material ?? "", @"(?:^|[^\p{L}\p{N}])[BВ]\s*(\d+(?:[.,]\d+)?)(?![\d.,])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            decimal value;
            return match.Success && decimal.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value) ? (decimal?)value : null;
        }

        public static int TypeDiameter(string name)
        {
            var match = Regex.Match(name ?? "", @"[ФØ⌀]\s*(\d+)(?![\d.,])", RegexOptions.IgnoreCase);
            int diameter;
            return match.Success && int.TryParse(match.Groups[1].Value, out diameter) ? diameter : 0;
        }

        private static decimal BaseLength(decimal concreteClass, int diameter)
        {
            decimal resistance;
            if (!ConcreteResistance.TryGetValue(concreteClass, out resistance))
                throw new InvalidOperationException("Для класса бетона B" + concreteClass + " не задано сопротивление растяжению.");
            if (diameter <= 0 || diameter > 32 && diameter != 36 && diameter != 40)
                throw new InvalidOperationException("Для Ø" + diameter + " не задан коэффициент сцепления с бетоном.");

            decimal eta2 = diameter <= 32 ? 1m : .9m;
            return 435m * diameter / (2.5m * eta2 * resistance * 4m);
        }

        public static double StapleLength(decimal concreteClass, int diameter)
        {
            return (double)(50 * Math.Ceiling(1.2m * BaseLength(concreteClass, diameter) / 50));
        }

        public static double ForDiameter(decimal concreteClass, int diameter)
        {
            decimal length = BaseLength(concreteClass, diameter);
            int minimum = Math.Max(200, 15 * diameter);
            length = Math.Max(length, minimum);
            int whole = (int)Math.Round(length, MidpointRounding.AwayFromZero);
            int remainder = whole % 50;
            int rounded = whole - remainder + (remainder > 2 ? 50 : 0);
            return rounded >= minimum ? rounded : (minimum + 49) / 50 * 50;
        }
    }
}
