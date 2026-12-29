using System;
using ZedGraph;

namespace ExtrusionUI.WindowForms.ZedGraphUserControl
{
    /// <summary>
    /// Fixed buffer of already-decimated points (~2 per pixel column) that ZedGraph draws from.
    /// Filled on the UI thread right before a frame is drawn (see ZedGraphUserControl.PrepareFrame),
    /// so ZedGraph never touches the live sample store. PointPair objects are preallocated and
    /// reused: drawing allocates nothing.
    /// </summary>
    public sealed class DecimatedPointList : IPointList
    {
        private readonly double[] _x;
        private readonly double[] _y;
        private readonly PointPair[] _points;
        private int _count;

        public DecimatedPointList(int capacity = 16384)
        {
            _x = new double[capacity];
            _y = new double[capacity];
            _points = new PointPair[capacity];
            for (int i = 0; i < capacity; i++) _points[i] = new PointPair();
        }

        public double[] XBuffer => _x;
        public double[] YBuffer => _y;
        public int Capacity => _x.Length;

        /// <summary>Publishes the first <paramref name="count"/> entries of XBuffer/YBuffer.</summary>
        public void SetCount(int count)
        {
            _count = Math.Max(0, Math.Min(count, _x.Length));
            for (int i = 0; i < _count; i++)
            {
                PointPair p = _points[i];
                p.X = _x[i];
                p.Y = _y[i];
            }
        }

        public void Clear() => _count = 0;

        public PointPair this[int index] => _points[index];

        public int Count => _count;

        public object Clone()
        {
            var c = new DecimatedPointList(Math.Max(1, _count));
            Array.Copy(_x, c._x, _count);
            Array.Copy(_y, c._y, _count);
            c.SetCount(_count);
            return c;
        }
    }
}
