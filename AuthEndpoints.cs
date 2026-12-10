using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup("/api/auth");

        auth.MapGet("/status", async (AppDbContext db, ClaimsPrincipal principal) =>
        {
            var setupRequired = !await db.Users.AnyAsync();
            return Results.Ok(new
            {
                setupRequired,
                authenticated = principal.Identity?.IsAuthenticated == true,
                username = principal.Identity?.IsAuthenticated == true ? principal.Identity?.Name : null,
                role = principal.FindFirst(ClaimTypes.Role)?.Value
            });
        });

        auth.MapPost("/setup", async (SetupRequest request, AppDbContext db, HttpContext context) =>
        {
            if (await db.Users.AnyAsync())
                return Results.Conflict(new { error = "Первоначальная настройка уже выполнена. Войдите в систему." });
            var validation = ValidateCredentials(request.Username, request.Password);
            if (validation is not null) return Results.BadRequest(new { error = validation });

            var user = new AppUser
            {
                Username = request.Username.Trim(),
                PasswordHash = PasswordUtil.Hash(request.Password),
                Role = "Editor",
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            await SignIn(context, user);
            return Results.Ok(new { username = user.Username, role = user.Role });
        });

        auth.MapPost("/register", async (SetupRequest request, AppDbContext db, HttpContext context) =>
        {
            // Самостоятельная регистрация доступна только после создания первого администратора.
            if (!await db.Users.AnyAsync())
                return Results.Conflict(new { error = "Сначала необходимо создать первую учётную запись администратора" });

            var validation = ValidateCredentials(request.Username, request.Password);
            if (validation is not null) return Results.BadRequest(new { error = validation });

            var username = request.Username.Trim();
            if (await db.Users.AnyAsync(x => x.Username.ToLower() == username.ToLower()))
                return Results.Conflict(new { error = "Пользователь с таким логином уже существует" });

            var user = new AppUser
            {
                Username = username,
                PasswordHash = PasswordUtil.Hash(request.Password),
                Role = "Viewer",
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(user);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                return Results.Conflict(new { error = "Пользователь с таким логином уже существует" });
            }

            await SignIn(context, user);
            return Results.Ok(new { username = user.Username, role = user.Role });
        });

        auth.MapPost("/login", async (LoginRequest request, AppDbContext db, HttpContext context) =>
        {
            var username = request.Username?.Trim() ?? "";
            var user = await db.Users.FirstOrDefaultAsync(x => x.Username.ToLower() == username.ToLower());
            if (user is null)
                return Results.Json(new { error = "Пользователь не найден. Проверьте логин или зарегистрируйтесь." }, statusCode: 401);
            if (!PasswordUtil.Verify(request.Password ?? "", user.PasswordHash))
                return Results.Json(new { error = "Неверный пароль. Попробуйте ещё раз." }, statusCode: 401);
            await SignIn(context, user);
            return Results.Ok(new { username = user.Username, role = user.Role });
        });

        auth.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new { success = true });
        }).RequireAuthorization();

        auth.MapGet("/users", async (AppDbContext db) =>
            await db.Users.AsNoTracking().OrderBy(x => x.Username)
                .Select(x => new { x.Id, x.Username, x.Role, x.CreatedAt }).ToListAsync())
            .RequireAuthorization("EditorOnly");

        auth.MapPost("/users", async (CreateUserRequest request, AppDbContext db) =>
        {
            var validation = ValidateCredentials(request.Username, request.Password);
            if (validation is not null) return Results.BadRequest(new { error = validation });
            var role = NormalizeRole(request.Role);
            if (role is null) return Results.BadRequest(new { error = "Роль должна быть Просмотр или Редактирование" });
            var username = request.Username.Trim();
            if (await db.Users.AnyAsync(x => x.Username.ToLower() == username.ToLower()))
                return Results.Conflict(new { error = "Пользователь с таким логином уже существует" });
            var user = new AppUser { Username = username, PasswordHash = PasswordUtil.Hash(request.Password), Role = role, CreatedAt = DateTime.UtcNow };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return Results.Created($"/api/auth/users/{user.Id}", new { user.Id, user.Username, user.Role, user.CreatedAt });
        }).RequireAuthorization("EditorOnly");

        auth.MapPut("/users/{id:int}/role", async (int id, SetRoleRequest request, AppDbContext db, ClaimsPrincipal principal) =>
        {
            var role = NormalizeRole(request.Role);
            if (role is null) return Results.BadRequest(new { error = "Роль должна быть Просмотр или Редактирование" });
            var user = await db.Users.FindAsync(id);
            if (user is null) return Results.NotFound(new { error = "Пользователь не найден" });
            if (user.Username == principal.Identity?.Name && role != "Editor")
                return Results.BadRequest(new { error = "Нельзя снять роль редактирования у своей учётной записи" });
            user.Role = role;
            await db.SaveChangesAsync();
            return Results.Ok(new { user.Id, user.Username, user.Role });
        }).RequireAuthorization("EditorOnly");
    }

    static string? NormalizeRole(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "viewer" or "просмотр" => "Viewer",
        "editor" or "редактирование" => "Editor",
        _ => null
    };

    static string? ValidateCredentials(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Trim().Length < 3 || username.Trim().Length > 80)
            return "Логин должен содержать от 3 до 80 символов";
        if (string.IsNullOrWhiteSpace(password) || password.Length < 10)
            return "Пароль должен содержать не менее 10 символов";
        return null;
    }

    static async Task SignIn(HttpContext context, AppUser user)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Username),
            new Claim(ClaimTypes.Role, user.Role)
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) });
    }
}

static class PasswordUtil
{
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 150_000, HashAlgorithmName.SHA256, 32);
        return $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string encoded)
    {
        try
        {
            var parts = encoded.Split('.');
            if (parts.Length != 3 || parts[0] != "v1") return false;
            var salt = Convert.FromBase64String(parts[1]);
            var expected = Convert.FromBase64String(parts[2]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, 150_000, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch { return false; }
    }
}
