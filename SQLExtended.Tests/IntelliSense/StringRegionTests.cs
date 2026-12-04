using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests.IntelliSense;

/// <summary>
/// <see cref="SqlQuotePairing.IsInsideString"/> is the gate that keeps completion out of string literals. A list
/// offered there inserts an identifier into text the statement will store, silently rewriting the value, and
/// nothing on screen reports that the list was in the wrong place. The scan runs from the top of the document
/// because a literal may have been opened on an earlier line, and the caret position is the whole answer: right
/// after the closing quote the statement is code again.
/// </summary>
public class StringRegionTests
{
    /// <summary>The <c>|</c> in a case marks the caret; it is removed before the text is handed to the scanner.</summary>
    private static bool IsInside(string sqlWithCaret)
    {
        int position = sqlWithCaret.IndexOf('|');
        Assert.True(position >= 0, "the case needs a | marking the caret");
        return SqlQuotePairing.IsInsideString(sqlWithCaret.Replace("|", string.Empty), position);
    }

    [Theory]
    [InlineData("SELECT '|")]                          // an opening quote and nothing after it
    [InlineData("SELECT 'abc|")]                       // an unterminated literal being typed
    [InlineData("SELECT 'abc|'")]                      // a complete literal, caret before the closing quote
    [InlineData("SELECT '|'")]                         // between the quotes of an empty literal
    [InlineData("SELECT N'abc|")]                      // N'...'
    [InlineData("SELECT n'abc|")]                      // ... and its lower-case spelling
    [InlineData("SELECT 'It''s |here'")]               // a doubled quote is an escape, not a terminator
    [InlineData("SELECT 'It''s|")]                     // ... even when the escape is the last thing typed
    [InlineData("SELECT 'line one\r\nline two|")]      // a literal opened on an earlier line
    [InlineData("SELECT 'a -- b|'")]                   // a comment marker inside a literal is just text
    [InlineData("-- it's fine\r\nSELECT 'ab|")]        // a quote in a line comment is not an opener
    [InlineData("/* it's fine */ SELECT 'ab|")]        // ... nor is one in a block comment
    [InlineData("EXEC ('SELECT * FROM dbo.T|")]        // a pass-through query is still a literal
    [InlineData("EXEC (N'SELECT * FROM dbo.T|")]       // ... with an N prefix too
    public void Inside_a_string_literal(string sqlWithCaret) => Assert.True(IsInside(sqlWithCaret));

    [Theory]
    [InlineData("SELECT 'abc'|")]                      // right after the closing quote the statement is code again
    [InlineData("SELECT 'abc'| + 'def")]               // ... even while a later literal is still open
    [InlineData("SELECT [It''s|]")]                    // a quote inside a bracketed identifier is not a literal
    [InlineData("SELECT [It''s] |FROM dbo.T")]         // ... and neither is one after the bracket closes
    [InlineData("SELECT \"It's| \" FROM dbo.T")]       // a quote inside a double-quoted identifier
    [InlineData("-- don't |")]                         // line comment
    [InlineData("/* it's |still a comment */")]        // block comment
    [InlineData("/* a /* it's |nested */ */")]         // T-SQL block comments nest
    [InlineData("EXEC ('SELECT 1') AT |LNK")]          // only the literal suppresses, not the whole EXEC ... AT clause
    [InlineData("SELECT 1 /* 'unterminated |")]        // an unterminated block comment is not a string
    public void Outside_a_string_literal(string sqlWithCaret) => Assert.False(IsInside(sqlWithCaret));

    [Fact]
    public void AtTheStartOfTheDocument_IsCode() => Assert.False(SqlQuotePairing.IsInsideString("SELECT 1", 0));

    [Fact]
    public void APositionPastTheEnd_IsClampedToTheEnd() => Assert.True(SqlQuotePairing.IsInsideString("SELECT 'a", 999));
}