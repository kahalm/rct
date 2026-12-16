namespace Rct.Api.DTOs;

/// <summary>Eine Konto-Zeile der Admin-Userliste.</summary>
public class AdminUserDto
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
    /// <summary>Von Hand vergebener Kurszugang — der aus RookHub steht getrennt.</summary>
    public bool CourseAccess { get; set; }
    public bool RookHubLinked { get; set; }
    /// <summary>Kurszugang ueber das RookHub-Recht (letzter bekannter Stand).</summary>
    public bool RookHubCourseAccess { get; set; }
    public bool IsTester { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class SetCourseAccessDto
{
    public bool Access { get; set; }
}

public class SetTesterDto
{
    public bool Tester { get; set; }
}
