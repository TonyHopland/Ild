namespace ILD.Data.Enums;

public enum UserToolKind
{
    /// <summary>A mise tool spec, as in <c>mise.toml</c>.</summary>
    ByName,

    /// <summary>A shell script that installs the tool into a folder ILD gives it.</summary>
    ByScript,
}
