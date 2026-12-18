using System;
using System.Collections.Generic;

namespace ToolCore.Utils
{
    /// <summary>
    /// Spreads tools over the ticks of their update interval, so that no tick carries more than its share of the work.
    /// A tool that works every N ticks takes the slot (0 to N-1) whose ticks carry the least work at that moment,
    /// counted over all tools whatever their interval. Owned by the session, so nothing survives a world unload.
    /// </summary>
    internal class TickScheduler
    {
        /// <summary>
        /// Load per tick over a window that the usual intervals divide (1-6, 8-10, 12, 15, 16, 18, 20, 24, 30, 36, 40, 45, 48, 60, 72, 80, 90, 120 and more).
        /// </summary>
        private const int Window = 720;

        private readonly int[] _load = new int[Window];

        /// <summary>
        /// An interval that does not divide the window is balanced only against tools with the same interval.
        /// </summary>
        private readonly Dictionary<int, int[]> _otherLoads = new Dictionary<int, int[]>();

        /// <summary>
        /// Takes the least loaded slot for a tool that works every interval ticks. Give it back with Release.
        /// </summary>
        internal int Take(int interval)
        {
            if (interval <= 1)
                return 0;

            if (Window % interval == 0)
            {
                var best = 0;
                var bestLoad = int.MaxValue;
                for (int slot = 0; slot < interval; slot++)
                {
                    var load = 0;
                    for (int t = slot; t < Window; t += interval)
                        load += _load[t];

                    if (load < bestLoad)
                    {
                        bestLoad = load;
                        best = slot;
                    }
                }

                for (int t = best; t < Window; t += interval)
                    _load[t]++;
                return best;
            }

            int[] loads;
            if (!_otherLoads.TryGetValue(interval, out loads))
            {
                loads = new int[interval];
                _otherLoads[interval] = loads;
            }

            var min = 0;
            for (int slot = 1; slot < interval; slot++)
            {
                if (loads[slot] < loads[min])
                    min = slot;
            }
            loads[min]++;
            return min;
        }

        internal void Release(int interval, int slot)
        {
            if (interval <= 1 || slot < 0 || slot >= interval)
                return;

            if (Window % interval == 0)
            {
                for (int t = slot; t < Window; t += interval)
                {
                    if (_load[t] > 0)
                        _load[t]--;
                }
                return;
            }

            int[] loads;
            if (_otherLoads.TryGetValue(interval, out loads) && loads[slot] > 0)
                loads[slot]--;
        }

        /// <summary>
        /// The number of tools working on the given tick, for the admin view and tests.
        /// </summary>
        internal int LoadAt(int tick)
        {
            return _load[((tick % Window) + Window) % Window];
        }

        internal void Clear()
        {
            Array.Clear(_load, 0, Window);
            _otherLoads.Clear();
        }
    }
}
