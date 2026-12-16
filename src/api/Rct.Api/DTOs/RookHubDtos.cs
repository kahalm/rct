using System.ComponentModel.DataAnnotations;

namespace Rct.Api.DTOs;

public class RookHubStatusDto
{
    public bool Enabled { get; set; }
}

public class RookHubStartDto
{
    [MaxLength(300)] public string? ReturnUrl { get; set; }
}

public class RookHubLinkStartDto
{
    public string? CurrentPassword { get; set; }
}

public class RookHubRedirectDto
{
    public string Url { get; set; } = string.Empty;
}

public class RookHubCompleteDto
{
    [Required, MaxLength(128)] public string Code { get; set; } = string.Empty;
    [Required, MaxLength(128)] public string State { get; set; } = string.Empty;
}

public class RookHubResultDto
{
    /// <summary>Neue Anmeldung; null beim Verbinden (die laufende Sitzung bleibt).</summary>
    public AuthResponseDto? Auth { get; set; }
    public string? ReturnUrl { get; set; }
}
