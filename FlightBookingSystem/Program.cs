using FlightBookingSystem.Data;
using FlightBookingSystem.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Render sets PORT; respect it when present (Dockerfile defaults to 10000).
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddControllersWithViews();

var connectionString = ResolveConnectionString(builder.Configuration);
// Fallback keeps the web process alive (and Render health checks green) even when
// no database env var was configured. DB-backed pages will report the problem.
if (string.IsNullOrWhiteSpace(connectionString))
    connectionString = "Host=localhost;Port=5432;Database=flight_booking;Username=postgres;Password=postgres";

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

builder.Services.AddScoped<ActivityLogger>();
builder.Services.AddHttpContextAccessor();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/Login";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
    });

// Lightweight health endpoint for Render (does not touch the database).
builder.Services.AddHealthChecks();

var app = builder.Build();

// Create the database and seed demo data on first run. Retry a few times because
// free-tier Postgres may be waking up; never crash the process on startup.
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

    for (var attempt = 1; attempt <= 5; attempt++)
    {
        try
        {
            DbInitializer.Initialize(db);
            logger.LogInformation("Database ready.");
            break;
        }
        catch (Exception ex) when (attempt < 5)
        {
            logger.LogWarning(ex, "Database init attempt {Attempt}/5 failed. Retrying in 5s...", attempt);
            Thread.Sleep(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            // Keep the app running so Render sees a live port and logs show the real error.
            logger.LogError(ex, "Database init failed after 5 attempts. App will start without seed data.");
        }
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health");

// Temporary diagnostics: shows DB connectivity without exposing the password.
app.MapGet("/dbcheck", async (IConfiguration config) =>
{
    var raw = config["DATABASE_URL"];
    if (string.IsNullOrWhiteSpace(raw))
        return Results.Text("DATABASE_URL is missing on this service.", statusCode: 503);

    string cs;
    string host;
    try
    {
        cs = BuildConnectionStringFromUrl(raw)!;
        host = new Npgsql.NpgsqlConnectionStringBuilder(cs).Host;
    }
    catch (Exception ex)
    {
        return Results.Text($"Bad DATABASE_URL: {ex.GetType().Name}: {ex.Message}", statusCode: 503);
    }

    try
    {
        await using var conn = new Npgsql.NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT 1", conn);
        var value = await cmd.ExecuteScalarAsync();
        return Results.Text($"OK | host={host} | ssl=Prefer | SELECT 1 = {value}");
    }
    catch (Exception ex)
    {
        return Results.Text($"FAIL | host={host} | {ex.GetType().Name}: {ex.Message}", statusCode: 503);
    }
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

// Accepts either a standard Npgsql connection string or a postgres:// URL
// (the format Render provides via DATABASE_URL / fromDatabase.connectionString).
// Returns null on missing/invalid config so the web service can still start.
static string? ResolveConnectionString(IConfiguration config)
{
    try
    {
        var url = config["DATABASE_URL"];
        if (!string.IsNullOrWhiteSpace(url))
            return BuildConnectionStringFromUrl(url);

        var alt = config["ConnectionStrings:DefaultConnection"];
        if (!string.IsNullOrWhiteSpace(alt))
            return BuildConnectionStringFromUrl(alt);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Database config error: {ex.Message}");
    }

    Console.Error.WriteLine("DATABASE_URL is missing or invalid; database features are disabled.");
    return null;
}

static string BuildConnectionStringFromUrl(string value)
{
    // Already a key/value Npgsql connection string.
    if (value.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        return value;

    if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
        !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Unsupported database connection string format.");

    var uri = new Uri(value);
    var userInfo = uri.UserInfo.Split(':', 2);
    var user = Uri.UnescapeDataString(userInfo[0]);
    var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "";
    var port = uri.Port > 0 ? uri.Port : 5432;
    var database = uri.AbsolutePath.TrimStart('/');

    var builder = new Npgsql.NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = port,
        Database = database,
        Username = user,
        Password = password,
        // Render internal connections support TLS with self-signed certs; Prefer
        // works with both TLS and plaintext and avoids certificate validation issues.
        SslMode = Npgsql.SslMode.Prefer
    };

    return builder.ConnectionString;
}
