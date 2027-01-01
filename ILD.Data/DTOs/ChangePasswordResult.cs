namespace ILD.Data.DTOs;

public enum ChangePasswordResult
{
    Changed,
    NotSignedIn,
    WrongCurrentPassword,
    TooShort,
    SameAsCurrent,
}
