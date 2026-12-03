using Microsoft.VisualStudio.Text;

namespace SQLExtended.IntelliSense;

/// <summary>
/// Which server and database the open completion session was built against, carried on the buffer rather
/// than passed around: the item manager and the commit manager see a session, not the source that opened
/// it, and the usage history is keyed by exactly this pair (the same <c>dbo.Orders</c> is a different object
/// in every database, and a table you use every day in one database must not rise in another).
///
/// <para>Written once when the list is composed (<c>SqlCompletionSource.InitializeCompletion</c>) and read
/// on every keystroke afterwards, so it holds the connection the items actually came from even if the user
/// switches the query window's database without the session being rebuilt.</para>
/// </summary>
internal static class CompletionScope
{
    internal const string ServerProperty = "SQLExtended.CompletionServer";
    internal const string DatabaseProperty = "SQLExtended.CompletionDatabase";

    internal static void Set(ITextBuffer buffer, string server, string database)
    {
        if (buffer == null)
            return;

        buffer.Properties[ServerProperty] = server ?? string.Empty;
        buffer.Properties[DatabaseProperty] = database ?? string.Empty;
    }

    internal static (string Server, string Database) Get(ITextBuffer buffer)
    {
        if (buffer == null)
            return (string.Empty, string.Empty);

        return (Read(buffer, ServerProperty), Read(buffer, DatabaseProperty));
    }

    private static string Read(ITextBuffer buffer, string key)
        => buffer.Properties.TryGetProperty(key, out string value) ? value ?? string.Empty : string.Empty;
}