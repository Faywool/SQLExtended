using System;
using SQLExtended.Localization;

namespace SQLExtended.Cache.Models;

internal sealed class CachedObject
{
    public string ConnectionKey { get; set; }
    public string DatabaseName { get; set; }
    public string SchemaName { get; set; }
    public string ObjectName { get; set; }

    /// <summary>
    /// Object type code from sys.objects: U (table), V (view), P (proc),
    /// FN (scalar function), IF (inline TVF), TF (table function), SN (synonym), TT (table type).
    /// </summary>
    public string ObjectType { get; set; }

    /// <summary>A synonym's <c>sys.synonyms.base_object_name</c>, as stored (fully bracketed); null for anything else.</summary>
    public string BaseObjectName { get; set; }

    /// <summary>
    /// The type code of the object a synonym points at, or null when it could not be resolved — a linked server,
    /// a database this login cannot read, or a target that no longer exists. Null for anything but a synonym.
    /// </summary>
    public string BaseObjectType { get; set; }

    public long RowCount { get; set; }
    public DateTime? CreateDate { get; set; }
    public DateTime? ModifyDate { get; set; }

    /// <summary>
    /// Stored proc/function/view definition body (from sys.sql_modules).
    /// </summary>
    public string Definition { get; set; }

    /// <summary>
    /// The module was created WITH ENCRYPTION, so <see cref="Definition"/> came back NULL from
    /// sys.sql_modules. Not persisted: it is re-derived on every load, and after a successful decryption
    /// pass the definition is filled in while this stays true — the text is real, the object is still
    /// encrypted on the server, and callers that report where a definition came from need to know both.
    /// </summary>
    public bool IsEncrypted { get; set; }

    public string ObjectTypeDisplay => ObjectType?.Trim() switch
    {
        "U" => Loc.Instance["L_Table_0424f6e7"],
        "V" => Loc.Instance["L_View_69bd4ef9"],
        "P" => Loc.Instance["L_Stored_Procedure_f5fb4804"],
        "FN" => Loc.Instance["L_Scalar_Function_93f32643"],
        "IF" => Loc.Instance["L_Inline_Table_Function_6cdaaa21"],
        "TF" => Loc.Instance["L_Table_Function_5c2e259a"],
        "SN" => Loc.Instance["L_Synonym_76ea3a6d"],
        "TT" => Loc.Instance["L_Table_Type_749d4cae"],
        _ => Loc.Instance["L_Object_2883f191"]
    };

    public string QualifiedName => $"[{SchemaName}].[{ObjectName}]";
}
