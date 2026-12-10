namespace BoxroomMultiRoom;

internal static class ApertureClip
{
    // Subtract a convex volume by clipping the remaining (inside) polygon at each
    // face. Emit disjoint exterior pieces as we go so no wall area is duplicated.
    // Distance >= 0 is inside. Return true if a positive-area interior was removed.
    internal static bool Subtract<T>(IReadOnlyList<T> polygon, int planes,
        Func<T, int, float> distance, Func<T, T, float, T> interpolate,
        Func<IReadOnlyList<T>, bool> hasArea, List<IReadOnlyList<T>> retained)
    {
        const float epsilon = .00001f;
        int start = retained.Count;
        IReadOnlyList<T> inside = polygon;
        for (int plane = 0; plane < planes; plane++)
        {
            var next = new List<T>(inside.Count + 1);
            var outside = new List<T>(inside.Count + 1);
            T previous = inside[inside.Count - 1];
            float prior = distance(previous, plane);
            foreach (T item in inside)
            {
                float current = distance(item, plane);
                if ((prior < -epsilon) != (current < -epsilon))
                {
                    float t = Math.Clamp(prior / (prior - current), 0f, 1f);
                    T split = interpolate(previous, item, t);
                    outside.Add(split);
                    next.Add(split);
                }
                if (current < -epsilon) outside.Add(item);
                else next.Add(item);
                previous = item;
                prior = current;
            }
            if (hasArea(outside)) retained.Add(outside);
            if (!hasArea(next))
            {
                retained.RemoveRange(start, retained.Count - start);
                retained.Add(polygon);
                return false;
            }
            inside = next;
        }
        return true;
    }
}
