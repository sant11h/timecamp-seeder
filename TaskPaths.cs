public static class TaskPaths
{
    // Task ID -> full path, e.g. "ITsynch / Suite 3.0 / Development".
    public static Dictionary<string, string> Build(IReadOnlyList<TaskInfo> tasks)
    {
        var byId = tasks.ToDictionary(t => t.Id, t => t);

        string PathOf(TaskInfo t)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var parts = new List<string> { t.Name };
            var cur = t;

            while (!string.IsNullOrWhiteSpace(cur.ParentId) && byId.TryGetValue(cur.ParentId!, out var p))
            {
                if (!seen.Add(p.Id)) break; // cycle guard
                parts.Add(p.Name);
                cur = p;
            }

            parts.Reverse();
            return string.Join(" / ", parts);
        }

        return tasks.ToDictionary(t => t.Id, PathOf);
    }
}
