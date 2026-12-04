namespace SQLExtended.IntelliSense;

/// <summary>
/// The two strings a table/view completion item carries: the text it inserts and the text the list filters on.
/// Kept free of the editor assemblies so the test project links it, the same split
/// <see cref="SqlIdentifierQuoting"/> exists for — both rules fail silently at the point they are applied.
/// </summary>
internal static class ObjectCompletionText
{
    /// <summary>
    /// The inserted name. <paramref name="includeSchema"/> is true where the typed prefix does not already name
    /// the schema: the bare <c>FROM</c> list and a database qualifier such as <c>OtherDb.</c> or
    /// <c>LinkedSrv.db.</c>. When it is false a schema (or the schema part of a four-part linked name) was typed
    /// and stays in the editor, so only the object name is inserted.
    ///
    /// A <c>dbo</c> object is qualified in the database-qualifier case too. Under a database qualifier a bare
    /// name resolves to that database's default schema, which is not necessarily <c>dbo</c>; writing the schema
    /// out is the only form whose meaning does not depend on a setting nobody can see from the editor. It also
    /// matches what the item displays.
    /// </summary>
    public static string InsertText(string schemaName, string objectName, bool includeSchema)
    {
        string quotedName = SqlIdentifierQuoting.QuoteObjectIfNeeded(objectName);
        return includeSchema && !string.IsNullOrEmpty(schemaName)
            ? $"{SqlIdentifierQuoting.QuoteIfNeeded(schemaName)}.{quotedName}"
            : quotedName;
    }

    /// <summary>
    /// The list's filter text: <c>schema.object</c> even where the item inserts the bare name, because the schema
    /// is a word the user may type to narrow the list. The quoted form is appended where it differs, so a user who
    /// starts with "[" — how you reach a name with a space in it — still matches the item.
    /// </summary>
    public static string FilterText(string displayText, string objectName)
    {
        string quotedName = SqlIdentifierQuoting.QuoteObjectIfNeeded(objectName);
        return quotedName == objectName
            ? $"{displayText} {objectName}"
            : $"{displayText} {objectName} {quotedName}";
    }
}