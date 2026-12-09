using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NetTopologySuite.IO;

public class GeoObject
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string? Description { get; set; }
    public Geometry Geometry { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

// То, что ходит между браузером и сервером
public record GeoObjectDto(
    int? Id, string Code, string Name, string Category,
    string? Description, JsonElement Geometry,
    DateTime? CreatedAt, DateTime? UpdatedAt, string? UpdatedBy);

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<GeoObject> GeoObjects => Set<GeoObject>();
    public DbSet<AppUser> Users => Set<AppUser>();

    static Geometry ReadWkt(string wkt)
{
    var g = new WKTReader().Read(wkt);
    g.SRID = 4326;
    return g;
}

protected override void OnModelCreating(ModelBuilder b)
{
    var converter = new ValueConverter<Geometry, string>(
        g => new WKTWriter().Write(g),
        s => ReadWkt(s));

    b.Entity<AppUser>(e =>
    {
        e.ToTable("Users");
        e.HasIndex(x => x.Username).IsUnique();
        e.Property(x => x.Username).HasMaxLength(80);
        e.Property(x => x.Role).HasMaxLength(20);
    });
    b.Entity<GeoObject>(e =>
    {
        e.HasIndex(x => x.Code).IsUnique();
        e.Property(x => x.Code).HasMaxLength(50);
        e.Property(x => x.Name).HasMaxLength(200);
        e.Property(x => x.Geometry).HasConversion(converter);
    });
}
}

public class AppUser
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = "Viewer";
    public DateTime CreatedAt { get; set; }
}

public record LoginRequest(string Username, string Password);
public record SetupRequest(string Username, string Password);
public record CreateUserRequest(string Username, string Password, string Role);
public record SetRoleRequest(string Role);
