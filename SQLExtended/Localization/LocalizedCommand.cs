using Microsoft.VisualStudio.Shell;
using System;
using System.ComponentModel.Design;

namespace SQLExtended.Localization;

/// <summary>
/// A command whose caption follows the interface language at run time. The command table still carries the
/// English text (that is what the shell paints before the package loads); every button declared with the
/// <c>TextChanges</c> command flag makes the shell ask the command for its text on each display instead of
/// caching the table's copy, and <see cref="OleMenuCommand.Text"/> is what it shows then.
/// <para>
/// The flag is what makes this work: an <see cref="OleMenuCommand"/> without it is still registered and still
/// executes, but the menu keeps rendering the command table's static English caption.
/// </para>
/// </summary>
internal static class LocalizedCommand
{
    public static OleMenuCommand Create(EventHandler handler, CommandID id, string textKey)
    {
        var command = new OleMenuCommand(handler, id);
        try
        {
            command.Text = Loc.Instance[textKey];
        }
        catch (Exception ex)
        {
            // A caption is never worth failing command registration over; the table's static text stays.
            Diagnostics.SQLExtendedLog.Warning("LocalizedCommand", $"Could not set the text for {textKey}", ex);
        }

        return command;
    }
}