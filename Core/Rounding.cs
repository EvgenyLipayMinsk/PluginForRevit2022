using System;

namespace PluginForRevit2022.Core
{
    internal static class Rounding
    {
        public static double CableLengthM(double meters)
        {
            Validate(meters, nameof(meters));
            double result = Math.Ceiling(Math.Round(meters, 6, MidpointRounding.AwayFromZero));
            return result == 0 ? 0.0 : result;
        }

        public static double CrossSectionUp(double mm2)
        {
            Validate(mm2, nameof(mm2));
            // Для таких больших значений точность double уже грубее 0,01 мм².
            if (mm2 >= 1e14) return mm2;
            double result = Math.Ceiling(Math.Round(mm2 * 100, 6, MidpointRounding.AwayFromZero)) / 100;
            return result == 0 ? 0.0 : result;
        }

        public static double CableShare(double meters, int digits) => Math.Round(meters, digits, MidpointRounding.AwayFromZero);

        public static int CableSummaryMetres(double meters) => (int)Math.Round(meters, MidpointRounding.ToEven);

        private static void Validate(double value, string name)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                throw new ArgumentOutOfRangeException(name, "Для округления нужно конечное неотрицательное число.");
        }
    }
}
