using System;
using System.Collections.Generic;

namespace CraftQueue.Shared
{
    public sealed class CollectFailureTracker
    {
        public const int WarnAfterFailures = 3;

        private readonly Dictionary<string, int> failures = new Dictionary<string, int>(StringComparer.Ordinal);

        public int Count
        {
            get { return this.failures.Count; }
        }
        public int RecordFailure(string recipeId)
        {
            int count;
            this.failures.TryGetValue(recipeId, out count);
            count++;
            this.failures[recipeId] = count;
            return count;
        }
        public static bool ShouldWarn(int consecutiveFailures)
        {
            return consecutiveFailures == WarnAfterFailures;
        }
        public int RecordSuccess(string recipeId)
        {
            int count;
            if (!this.failures.TryGetValue(recipeId, out count))
                return 0;
            this.failures.Remove(recipeId);
            return count;
        }
        public void Forget(string recipeId)
        {
            this.failures.Remove(recipeId);
        }
    }
}
