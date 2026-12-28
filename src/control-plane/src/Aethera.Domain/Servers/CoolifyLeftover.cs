namespace Aethera.Domain;

public enum CoolifyLeftoverKind
{
    /// <summary>A Docker volume of something Coolify ran.</summary>
    Volume = 0,

    /// <summary>An encrypted archive of such a volume, in the agent's backup directory.</summary>
    Archive = 1,
}

/// <summary>
/// Data from Coolify that is still on a server (ADR 0022). The volumes are written down when their containers are removed, because nothing else says
/// afterwards whose they were; the archives when they are made. A row stays when its object is deleted.
/// </summary>
public class CoolifyLeftover : Entity
{
    public Guid ServerId { get; set; }
    public Server Server { get; set; } = null!;
    public CoolifyLeftoverKind Kind { get; set; }

    /// <summary>The volume's name, or the archive's path below the agent's backup directory.</summary>
    public required string Name { get; set; }

    /// <summary>The volume an archive was made of.</summary>
    public string? Source { get; set; }

    /// <summary>What it belonged to, for people.</summary>
    public string? Owner { get; set; }

    /// <summary>Where that saw the volume.</summary>
    public string? Path { get; set; }

    public long? SizeBytes { get; set; }

    /// <summary>A volume whose data was copied to Aethera and archived. Any other one is archived before it is deleted.</summary>
    public bool Copied { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RemovedAt { get; set; }
}
