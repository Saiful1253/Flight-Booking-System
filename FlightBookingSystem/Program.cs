using FlightBookingSystem.Data;
using FlightBookingSystem.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Render sets PORT; respect it when present (Dockerfile defaults to 10000).
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var config = builder.Configuration;

builder.Services.AddControllersWithViews();

// Probe the configured host first, then Render's regional public hosts. Render's
// internal hostname only resolves inside the same region; when the web service
// and database are in different regions, the public host is required.
var connectionString = await ResolveReachableConnectionStringAsync(config);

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
app.MapGet("/dbcheck", async () =>
{
    var raw = config["DATABASE_URL"] ?? config["ConnectionStrings:DefaultConnection"];
    if (string.IsNullOrWhiteSpace(raw))
        return Results.Text("DATABASE_URL is missing on this service.", statusCode: 503);

    var failures = new List<string>();
    try
    {
        var preview = raw.StartsWith("postgres", StringComparison.OrdinalIgnoreCase)
            ? DescribeDatabaseUrl(raw)
            : "key/value connection string";
        failures.Add($"CONFIG | {preview}");

        foreach (var candidate in BuildConnectionStringCandidates(raw))
        {
            var settings = new Npgsql.NpgsqlConnectionStringBuilder(candidate);
            var host = settings.Host;
            var ssl = settings.SslMode;
            try
            {
                await using var conn = new Npgsql.NpgsqlConnection(candidate);
                await conn.OpenAsync();
                await using var cmd = new Npgsql.NpgsqlCommand("SELECT 1", conn);
                var value = await cmd.ExecuteScalarAsync();
                return Results.Text($"OK | host={host} | SELECT 1 = {value}");
            }
            catch (Exception ex)
            {
                var message = ex.Message.Length > 180 ? ex.Message[..180] : ex.Message;
                failures.Add($"FAIL | {host} | ssl={ssl} | {ex.GetType().Name}: {message}");
            }
        }
    }
    catch (Exception ex)
    {
        return Results.Text($"Bad database config: {ex.GetType().Name}: {ex.Message}", statusCode: 503);
    }

    return Results.Text(string.Join("\n", failures), statusCode: 503);
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

// Accepts either a standard Npgsql connection string or a postgres:// URL
// (the format Render provides via DATABASE_URL / fromDatabase.connectionString).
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

    return new Npgsql.NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = port,
        Database = database,
        Username = user,
        Password = password,
        // Render internal connections support TLS with self-signed certificates.
        SslMode = Npgsql.SslMode.Prefer
    }.ConnectionString;
}

static async Task<string?> ResolveReachableConnectionStringAsync(IConfiguration config)
{
    var raw = config["DATABASE_URL"] ?? config["ConnectionStrings:DefaultConnection"];
    if (string.IsNullOrWhiteSpace(raw))
    {
        Console.Error.WriteLine("DATABASE_URL is missing; database features are disabled.");
        return null;
    }

    try
    {
        foreach (var candidate in BuildConnectionStringCandidates(raw))
        {
            var settings = new Npgsql.NpgsqlConnectionStringBuilder(candidate);
            var host = settings.Host;
            var ssl = settings.SslMode;
            try
            {
                await using var conn = new Npgsql.NpgsqlConnection(candidate);
                await conn.OpenAsync();
                await using var cmd = new Npgsql.NpgsqlCommand("SELECT 1", conn);
                await cmd.ExecuteScalarAsync();

                Console.WriteLine($"Database reachable via {host}.");
                return candidate;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Database candidate {host} (ssl={ssl}) failed: {ex.Message}");
            }
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Database config error: {ex.Message}");
    }

    Console.Error.WriteLine("No reachable database host found; database features are disabled.");
    return null;
}

static IEnumerable<string> BuildConnectionStringCandidates(string raw)
{
    var baseCs = BuildConnectionStringFromUrl(raw);
    var baseHost = new Npgsql.NpgsqlConnectionStringBuilder(baseCs).Host;

    var hosts = new List<string> { baseHost };

    // Internal Render hosts have no dot. If the service is in a different region,
    // try the matching public host for each Render region.
    if (!baseHost.Contains('.'))
    {
        string[] regions = ["oregon", "ohio", "virginia", "frankfurt", "singapore"];
        hosts.AddRange(regions.Select(region => $"{baseHost}.{region}-postgres.render.com"));
    }

    // External Render connections use managed TLS certificates. Try the common
    // modes in order; internal/self-signed setups may only work with Require.
    Npgsql.SslMode[] modes =
    [
        Npgsql.SslMode.Require,
        Npgsql.SslMode.VerifyFull,
        Npgsql.SslMode.Prefer
    ];

    foreach (var host in hosts)
    {
        foreach (var mode in modes)
        {
            yield return new Npgsql.NpgsqlConnectionStringBuilder(baseCs)
            {
                Host = host,
                SslMode = mode,
                Timeout = 3
            }.ConnectionString;
        }
    }
}

static string DescribeDatabaseUrl(string raw)
{
    try
    {
        var uri = new Uri(raw);
        var userInfo = uri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(userInfo[0]);
        var passwordLength = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]).Length : 0;
        return $"scheme={uri.Scheme} host={uri.Host} port={uri.Port} " +
               $"user={user} db={uri.AbsolutePath.TrimStart('/')} passwordLength={passwordLength}";
    }
    catch (Exception ex)
    {
        return $"unparseable URL: {ex.Message}";
    }
}
