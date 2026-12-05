using System;

namespace DesktopAICompanion
{
    internal static partial class Program
    {
        private static void TestSurfaceOcclusionWalkBound()
        {
            int limit = DesktopWindows.MaximumSurfaceWalkHandles;
            var order = new IntPtr[limit + 1];
            for (int i = 0; i < order.Length; i++) order[i] = new IntPtr(i + 1);
            IntPtr surface = new IntPtr(order.Length + 1);
            int reads = 0;

            bool IsCovered(IntPtr[] handles, IntPtr stoodOn, IntPtr cover)
            {
                reads = 0;
                IntPtr NextWindow(IntPtr previous)
                {
                    // The invented handles start at one, so each handle is the index of its successor.
                    reads++;
                    int nextIndex = previous.ToInt32();
                    return nextIndex < handles.Length ? handles[nextIndex] : IntPtr.Zero;
                }
                return DesktopWindows.IsSurfaceCovered(stoodOn, NextWindow, window => window == cover);
            }

            AssertFalse(IsCovered(order, surface, order[limit]),
                "A covering window just beyond the z-order bound must leave the pet on its surface.");
            AssertEqual(limit, reads, "The walk must stop fetching handles at the bound.");
            AssertTrue(IsCovered(order, surface, order[limit - 1]), "The last window inside the bound can cover the pet.");
            AssertFalse(IsCovered(order, order[0], order[1]), "A window behind the pet's surface cannot cover it.");
            AssertEqual(1, reads, "The walk must stop at the pet's surface.");
            AssertFalse(IsCovered(new IntPtr[0], surface, order[0]), "An empty window order leaves the surface uncovered.");
        }
    }
}
