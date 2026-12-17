using System;
using System.Diagnostics;

namespace PluginForRevit2022.Core
{
    internal sealed class OperationBudget
    {
        public const int DefaultMaxElements = 500;
        public const double DefaultTimeLimitSec = 30;
        public const double MaxConnectionTimeSec = 30;
        private readonly Stopwatch _clock;
        private readonly double _limitSec;

        public OperationBudget(double timeLimitSec = DefaultTimeLimitSec)
        {
            if (double.IsNaN(timeLimitSec) || double.IsInfinity(timeLimitSec) || timeLimitSec <= 0)
                throw new ArgumentOutOfRangeException(nameof(timeLimitSec), "Предел времени должен быть положительным числом.");
            _clock = Stopwatch.StartNew();
            _limitSec = timeLimitSec;
        }

        private OperationBudget(Stopwatch clock, double deadlineSec)
        {
            _clock = clock;
            _limitSec = deadlineSec;
        }

        internal static double ConnectionLimitSec(double remainingSec) =>
            Math.Max(0, Math.Min(MaxConnectionTimeSec, remainingSec));

        internal OperationBudget ForConnection()
        {
            double elapsed = _clock.Elapsed.TotalSeconds;
            return new OperationBudget(_clock, Math.Min(_limitSec, elapsed + ConnectionLimitSec(_limitSec - elapsed)));
        }

        public bool Expired => _clock.Elapsed.TotalSeconds >= _limitSec;
    }
}
