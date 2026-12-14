namespace CopyKeel.Core;

internal static class SortWork
{
    internal static void Sort<T>(List<T> items, Comparison<T> compare, Action checkpoint)
    {
        checkpoint();
        if (items.Count < 2_048)
        {
            items.Sort(compare);
            return;
        }
        var comparisons = 0;
        try
        {
            items.Sort((left, right) =>
            {
                if ((++comparisons & 4095) == 0)
                    checkpoint();
                return compare(left, right);
            });
        }
        catch (InvalidOperationException failure) when (failure.InnerException is OperationCanceledException cancelled)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cancelled);
        }
        checkpoint();
    }
}
