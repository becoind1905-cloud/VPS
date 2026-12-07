using EkkoBatchVideo.AuthServer;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
var users = new ConcurrentDictionary<string, User>(StringComparer.OrdinalIgnoreCase);
var tokens = new ConcurrentDictionary<string, Session>();
var resetTokens = new ConcurrentDictionary<string, ResetToken>();
var dataDirectory = Environment.GetEnvironmentVariable("EKKO_DATA_DIR") ?? AppContext.BaseDirectory;
Directory.CreateDirectory(dataDirectory);
var database = Path.Combine(dataDirectory, "accounts.json");
var trialDatabase = Path.Combine(dataDirectory, "device-trials.json");
var trialClaims = new ConcurrentDictionary<string, TrialClaim>(StringComparer.Ordinal);
var registrationGate = new object();
var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
var adminKey = Environment.GetEnvironmentVariable("EKKO_ADMIN_KEY") ?? "change-this-admin-key";
var requireDatabase = string.Equals(Environment.GetEnvironmentVariable("RENDER"), "true", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(Environment.GetEnvironmentVariable("EKKO_REQUIRE_DATABASE"), "true", StringComparison.OrdinalIgnoreCase);
var availability = new DatabaseAvailability(requireDatabase || !string.IsNullOrWhiteSpace(databaseUrl));
if (!availability.Persistent)
{
    if (File.Exists(database))
        foreach (var user in JsonSerializer.Deserialize<List<User>>(File.ReadAllText(database)) ?? []) users[user.Email] = user;
    if (File.Exists(trialDatabase))
        foreach (var claim in JsonSerializer.Deserialize<List<TrialClaim>>(File.ReadAllText(trialDatabase)) ?? []) trialClaims[claim.DeviceKey] = claim;
    foreach (var user in users.Values.Where(u => !string.IsNullOrWhiteSpace(u.DeviceId)))
    {
        var key = DeviceClaimKey("login", user.DeviceId!);
        trialClaims.TryAdd(key, new TrialClaim(key, user.Email, DateTimeOffset.UtcNow));
    }
    SaveTrialClaims();
    availability.Connected();
}
else
{
    // Bind HTTP before touching Postgres: an unavailable database must not crash the web server.
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => RecoverDatabaseAsync(app.Lifetime.ApplicationStopping)));
}

void LoadDatabase()
{
    if (string.IsNullOrWhiteSpace(databaseUrl)) throw new InvalidOperationException("Persistent database configuration is required.");
    var loadedUsers = new List<User>();
    var loadedClaims = new List<TrialClaim>();
    using var connection = new NpgsqlConnection(NormalizeConnectionString(databaseUrl!));
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using (var schema = new NpgsqlCommand("CREATE TABLE IF NOT EXISTS accounts (email text PRIMARY KEY, password_hash text NOT NULL, expires_at timestamptz NOT NULL, device_id text NULL); ALTER TABLE accounts ADD COLUMN IF NOT EXISTS device_id text NULL; CREATE TABLE IF NOT EXISTS device_trial_claims (device_key text PRIMARY KEY, account_name text NOT NULL, claimed_at timestamptz NOT NULL)", connection, transaction))
        schema.ExecuteNonQuery();
    using (var command = new NpgsqlCommand("SELECT email,password_hash,expires_at,device_id FROM accounts", connection, transaction))
    using (var reader = command.ExecuteReader())
        while (reader.Read()) loadedUsers.Add(new User(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
    foreach (var user in loadedUsers.Where(u => !string.IsNullOrWhiteSpace(u.DeviceId)))
    {
        using var seed = new NpgsqlCommand("INSERT INTO device_trial_claims(device_key,account_name,claimed_at) VALUES($1,$2,$3) ON CONFLICT(device_key) DO NOTHING", connection, transaction);
        seed.Parameters.AddWithValue(DeviceClaimKey("login", user.DeviceId!));
        seed.Parameters.AddWithValue(user.Email); seed.Parameters.AddWithValue(DateTimeOffset.UtcNow); seed.ExecuteNonQuery();
    }
    using (var command = new NpgsqlCommand("SELECT device_key,account_name,claimed_at FROM device_trial_claims", connection, transaction))
    using (var reader = command.ExecuteReader())
        while (reader.Read()) loadedClaims.Add(new TrialClaim(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
    transaction.Commit();
    // Publish a complete snapshot only after every read/migration succeeds. Never fall back to an empty local store.
    users.Clear(); foreach (var user in loadedUsers) users[user.Email] = user;
    trialClaims.Clear(); foreach (var claim in loadedClaims) trialClaims[claim.DeviceKey] = claim;
}

async Task RecoverDatabaseAsync(CancellationToken stopping)
{
    var failures = 0;
    var probeSeconds = int.TryParse(Environment.GetEnvironmentVariable("EKKO_DB_PROBE_SECONDS"), out var interval) ? Math.Clamp(interval, 1, 60) : 15;
    try
    {
        while (!stopping.IsCancellationRequested)
        {
            await availability.Gate.WaitAsync(stopping);
            try
            {
                if (!availability.Ready) LoadDatabase();
                else
                {
                    using var connection = new NpgsqlConnection(NormalizeConnectionString(databaseUrl!));
                    await connection.OpenAsync(stopping);
                    using var command = new NpgsqlCommand("SELECT 1", connection);
                    await command.ExecuteScalarAsync(stopping);
                }
                if (!availability.Ready) app.Logger.LogInformation("Database connection restored; account snapshot loaded.");
                availability.Connected(); failures = 0;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                availability.Disconnected(); failures++;
                app.Logger.LogWarning("Database unavailable ({ErrorType}, SQL state {SqlState}); automatic recovery remains active.", ex.GetType().Name, (ex as PostgresException)?.SqlState ?? "connection");
            }
            finally { availability.Gate.Release(); }
            var delay = failures == 0 ? probeSeconds : Math.Min(30, 2 * Math.Pow(2, Math.Min(failures - 1, 4)));
            await Task.Delay(TimeSpan.FromSeconds(delay), stopping);
        }
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
}

app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api") || context.Request.Path == "/api/health" || context.Request.Path == "/api/live" || context.Request.Path == "/api/ready")
    { await next(context); return; }
    // Serialize state mutations and recovery, including first-device binding and administrative writes.
    if (!availability.Ready) { await Unavailable(context); return; }
    await availability.Gate.WaitAsync(context.RequestAborted);
    try
    {
        if (!availability.Ready) { await Unavailable(context); return; }
        var savedUsers = users.Values.Select(u => new User(u.Email, u.PasswordHash, u.ExpiresAt, u.DeviceId)).ToArray();
        var savedClaims = trialClaims.Values.ToArray(); var savedTokens = tokens.ToArray(); var savedResets = resetTokens.ToArray();
        try { await next(context); }
        catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException)
        {
            // A failed write must never leave an uncommitted activation/password/device in memory.
            users.Clear(); foreach (var user in savedUsers) users[user.Email] = user;
            trialClaims.Clear(); foreach (var claim in savedClaims) trialClaims[claim.DeviceKey] = claim;
            tokens.Clear(); foreach (var pair in savedTokens) tokens[pair.Key] = pair.Value;
            resetTokens.Clear(); foreach (var pair in savedResets) resetTokens[pair.Key] = pair.Value;
            if (availability.Persistent) availability.Disconnected();
            app.Logger.LogWarning("Account operation unavailable ({ErrorType}, SQL state {SqlState}); request state rolled back.", ex.GetType().Name, (ex as PostgresException)?.SqlState ?? "storage");
            if (context.Response.HasStarted) throw;
            context.Response.Clear(); await Unavailable(context);
        }
    }
    finally { availability.Gate.Release(); }
});
async Task Unavailable(HttpContext context)
{
    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    context.Response.Headers.RetryAfter = "5";
    context.Response.Headers.CacheControl = "no-store";
    await context.Response.WriteAsJsonAsync(new { code = "database_unavailable", message = "Máy chủ đang kết nối lại cơ sở dữ liệu. Thông tin tài khoản được giữ nguyên; vui lòng thử lại sau." }, context.RequestAborted);
}

static string DeviceClaimKey(string kind, string id) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(kind + ":" + id.Trim().ToUpperInvariant())));
void SaveTrialClaims()
{
    var temporary = trialDatabase + ".tmp";
    File.WriteAllText(temporary, JsonSerializer.Serialize(trialClaims.Values));
    File.Move(temporary, trialDatabase, true);
}
bool CreateTrialAccount(User user, string trialDeviceId, string deviceId)
{
    var now = DateTimeOffset.UtcNow;
    var claims = new[] { DeviceClaimKey("machine", trialDeviceId), DeviceClaimKey("login", deviceId) }
        .Select(key => new TrialClaim(key, user.Email, now)).ToArray();
    if (claims.Any(c => trialClaims.ContainsKey(c.DeviceKey))) return false;
    if (!string.IsNullOrWhiteSpace(databaseUrl))
    {
        using var connection = new NpgsqlConnection(NormalizeConnectionString(databaseUrl));
        connection.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var claim in claims)
        {
            using var reserve = new NpgsqlCommand("INSERT INTO device_trial_claims(device_key,account_name,claimed_at) VALUES($1,$2,$3) ON CONFLICT(device_key) DO NOTHING", connection, transaction);
            reserve.Parameters.AddWithValue(claim.DeviceKey);
            reserve.Parameters.AddWithValue(claim.AccountName);
            reserve.Parameters.AddWithValue(claim.ClaimedAt);
            // Unique index also prevents simultaneous requests on different server instances.
            if (reserve.ExecuteNonQuery() != 1) { transaction.Rollback(); return false; }
        }
        using var account = new NpgsqlCommand("INSERT INTO accounts(email,password_hash,expires_at,device_id) VALUES($1,$2,$3,$4)", connection, transaction);
        account.Parameters.AddWithValue(user.Email);
        account.Parameters.AddWithValue(user.PasswordHash);
        account.Parameters.AddWithValue(user.ExpiresAt);
        account.Parameters.AddWithValue(user.DeviceId!);
        account.ExecuteNonQuery();
        transaction.Commit();
        users[user.Email] = user;
        foreach (var claim in claims) trialClaims[claim.DeviceKey] = claim;
    }
    else
    {
        foreach (var claim in claims) trialClaims[claim.DeviceKey] = claim;
        // Persist claims first; a crash must never grant another free trial.
        SaveTrialClaims();
        users[user.Email] = user;
        Save();
    }
    return true;
}

void Save() {
    if (string.IsNullOrWhiteSpace(databaseUrl)) {
        var temporary = database + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(users.Values)); File.Move(temporary, database, true); return;
    }
    using var connection = new NpgsqlConnection(NormalizeConnectionString(databaseUrl)); connection.Open();
    using var transaction = connection.BeginTransaction();
    foreach (var user in users.Values) {
        using var command = new NpgsqlCommand("INSERT INTO accounts(email,password_hash,expires_at,device_id) VALUES($1,$2,$3,$4) ON CONFLICT(email) DO UPDATE SET password_hash=EXCLUDED.password_hash,expires_at=EXCLUDED.expires_at,device_id=EXCLUDED.device_id", connection, transaction);
        command.Parameters.AddWithValue(user.Email); command.Parameters.AddWithValue(user.PasswordHash); command.Parameters.AddWithValue(user.ExpiresAt); command.Parameters.AddWithValue((object?)user.DeviceId ?? DBNull.Value); command.ExecuteNonQuery();
    }
    transaction.Commit();
}
static string NormalizeConnectionString(string value) {
    NpgsqlConnectionStringBuilder result;
    if (value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)) {
        var uri = new Uri(value); var userInfo = uri.UserInfo.Split(':', 2);
        result = new NpgsqlConnectionStringBuilder { Host = uri.Host, Port = uri.Port > 0 ? uri.Port : 5432, Username = Uri.UnescapeDataString(userInfo[0]), Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "", Database = uri.AbsolutePath.Trim('/'), SslMode = SslMode.Require };
    } else {
        var original = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = value };
        result = new NpgsqlConnectionStringBuilder();
        foreach (string key in original.Keys) result[key.Equals("user", StringComparison.OrdinalIgnoreCase) ? "Username" : key] = original[key];
    }
    result.Timeout = result.Timeout > 0 ? Math.Min(result.Timeout, 6) : 6;
    result.CommandTimeout = result.CommandTimeout > 0 ? Math.Min(result.CommandTimeout, 15) : 15;
    result.KeepAlive = 30;
    return result.ConnectionString;
}
static string Hash(string value) => Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(value, "EkkoAuth"u8.ToArray(), 120_000, HashAlgorithmName.SHA256, 32));
static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

app.MapGet("/api/live", () => Results.Ok(new { status = "alive" }));
app.MapGet("/api/health", (HttpContext context) => {
    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(availability.Health(), statusCode: availability.Ready ? 200 : 503);
});
app.MapGet("/api/ready", () => Results.Json(availability.Health(), statusCode: availability.Ready ? 200 : 503));

app.MapPost("/api/auth/register", (RegisterRequest request) => {
    var email = request.Email?.Trim().ToLowerInvariant() ?? "";
    if (email.Length < 1 || string.IsNullOrEmpty(request.Password)) return Results.BadRequest(new { message = "Tài khoản hoặc mật khẩu đang để trống." });
    var device = NormalizeDevice(request.DeviceId);
    var trialDevice = NormalizeDevice(request.TrialDeviceId);
    if (device is null || device.Length > 256 || trialDevice is null || trialDevice.Length != 64 || !trialDevice.All(Uri.IsHexDigit))
        return Results.BadRequest(new { message = "Không nhận diện được máy để cấp dùng thử. Hãy cập nhật Ekko Tools lên bản mới." });
    lock (registrationGate)
    {
        if (users.ContainsKey(email)) return Results.Conflict(new { message = "Tài khoản đã tồn tại." });
        var user = new User(email, Hash(request.Password), DateTimeOffset.UtcNow.AddHours(1), device);
        try
        {
            if (!CreateTrialAccount(user, trialDevice, device))
                return Results.Json(new { message = "Máy này đã đăng ký tài khoản hoặc nhận dùng thử rồi. Hãy đăng nhập tài khoản cũ hoặc liên hệ admin để gia hạn." }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Conflict(new { message = "Tài khoản đã tồn tại." });
        }
        return Login(email, request.Password, device);
    }
});
app.MapPost("/api/auth/login", (LoginRequest request) => Login(request.Email.Trim().ToLowerInvariant(), request.Password, request.DeviceId));
app.MapPost("/api/auth/change-password", (ChangePasswordRequest request) => {
    if (!TryResolveSession(request.Token, out var session) || !users.TryGetValue(session.Email, out var user) || user.PasswordHash != Hash(request.CurrentPassword) || request.NewPassword.Length < 1) return Results.BadRequest(new { message = "Mật khẩu hiện tại không đúng hoặc mật khẩu mới đang để trống." });
    user.PasswordHash = Hash(request.NewPassword); Save(); return Results.Ok(new { message = "Đã đổi mật khẩu." });
});
app.MapPost("/api/auth/forgot-password", async (ForgotRequest request) => {
    var email = request.Email.Trim().ToLowerInvariant();
    var sent = false;
    if (users.TryGetValue(email, out _)) {
        var token = NewToken(); resetTokens[token] = new ResetToken(email, DateTimeOffset.UtcNow.AddMinutes(30));
        var key = Environment.GetEnvironmentVariable("RESEND_API_KEY");
        var from = Environment.GetEnvironmentVariable("MAIL_FROM") ?? "onboarding@resend.dev";
        var publicUrl = Environment.GetEnvironmentVariable("PUBLIC_URL") ?? "https://vps-x317.onrender.com";
        if (!string.IsNullOrWhiteSpace(key)) { using var client = new HttpClient(); client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key); var response = await client.PostAsJsonAsync("https://api.resend.com/emails", new { from, to = new[] { email }, subject = "Đặt lại mật khẩu Ekko Tools", html = $"<p>Bấm vào liên kết để đặt lại mật khẩu (có hiệu lực 30 phút):</p><p><a href=\"{publicUrl}/reset.html?token={token}\">Đặt lại mật khẩu</a></p>" }); sent = response.IsSuccessStatusCode; }
    }
    return Results.Ok(new { message = sent ? "Đã gửi liên kết đặt lại mật khẩu." : "Chưa cấu hình email; hãy liên hệ quản trị viên để đặt mật khẩu tạm thời.", emailSent = sent });
});
app.MapPost("/api/auth/reset-password", (ResetRequest request) => {
    if (!resetTokens.TryRemove(request.Token, out var reset) || reset.ExpiresAt <= DateTimeOffset.UtcNow || !users.TryGetValue(reset.Email, out var user) || request.Password.Length < 1) return Results.BadRequest(new { message = "Liên kết không hợp lệ hoặc mật khẩu đang để trống." });
    user.PasswordHash = Hash(request.Password); Save(); return Results.Ok(new { message = "Đã đổi mật khẩu." });
});
app.MapPost("/api/auth/check", (CheckRequest request) => {
    if (!TryResolveSession(request.Token, out var session) || session.ExpiresAt <= DateTimeOffset.UtcNow) return Results.Unauthorized();
    if (!users.TryGetValue(session.Email, out var user)) return Results.Unauthorized();
    if (!DeviceMatches(user, session.DeviceId) || !DeviceMatches(user, request.DeviceId)) return Results.Json(new { message = "Tài khoản này đang gắn với máy khác." }, statusCode: StatusCodes.Status403Forbidden);
    return Results.Ok(new { valid = user.ExpiresAt > DateTimeOffset.UtcNow, email = user.Email, expiresAt = user.ExpiresAt });
});
// Các API nghiệp vụ có thể dùng cùng quy tắc này: token hợp lệ và tài khoản còn hạn.
app.MapGet("/api/protected/ping", (HttpRequest request) => {
    var token = request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
    if (!TryResolveSession(token, out var session) || !users.TryGetValue(session.Email, out var user) || user.ExpiresAt <= DateTimeOffset.UtcNow)
        return Results.Json(new { message = "Tài khoản hết hạn hoặc token không hợp lệ." }, statusCode: StatusCodes.Status403Forbidden);
    return Results.Ok(new { authorized = true, email = user.Email, expiresAt = user.ExpiresAt });
});
bool IsAdmin(HttpRequest request) => request.Headers.TryGetValue("X-Admin-Key", out var key) && key == adminKey;
app.MapGet("/api/admin/users", (HttpRequest request) => {
    if (!IsAdmin(request)) return Results.Unauthorized();
    return Results.Ok(users.Values.OrderBy(u => u.Email).Select(u => new { u.Email, u.ExpiresAt, active = u.ExpiresAt > DateTimeOffset.UtcNow, deviceLocked = !string.IsNullOrWhiteSpace(u.DeviceId) }));
});
app.MapGet("/api/admin/backup", (HttpRequest request) => {
    if (!IsAdmin(request)) return Results.Unauthorized();
    var json = System.Text.Json.JsonSerializer.Serialize(users.Values.OrderBy(u => u.Email));
    return Results.File(System.Text.Encoding.UTF8.GetBytes(json), "application/json", $"ekko-accounts-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
});
app.MapGet("/api/admin/backup-device-trials", (HttpRequest request) => {
    if (!IsAdmin(request)) return Results.Unauthorized();
    return Results.File(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(trialClaims.Values)), "application/json", $"ekko-device-trials-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
});
app.MapPost("/api/admin/users", (AdminCreateUserRequest request, HttpRequest http) => {
    if (!IsAdmin(http)) return Results.Unauthorized();
    var email = request.Email.Trim().ToLowerInvariant();
    if (email.Length < 1 || request.Password.Length < 1) return Results.BadRequest(new { message = "Tài khoản hoặc mật khẩu đang để trống." });
    if (users.ContainsKey(email)) return Results.Conflict(new { message = "Tài khoản đã tồn tại." });
    var expiresAt = request.ExpiresAt ?? (request.Hours != 0
        ? DateTimeOffset.UtcNow.AddHours(Math.Clamp(request.Hours, -87600, 87600))
        : request.Days != 0
            ? DateTimeOffset.UtcNow.AddDays(Math.Clamp(request.Days, -3650, 3650))
            : DateTimeOffset.UtcNow);
    var user = new User(email, Hash(request.Password), expiresAt);
    users[email] = user;
    Save();
    return Results.Ok(new { user.Email, user.ExpiresAt, active = user.ExpiresAt > DateTimeOffset.UtcNow, deviceLocked = false });
});
app.MapPost("/api/admin/users/{email}/expiry", (string email, ExpiryRequest request, HttpRequest http) => {
    if (!IsAdmin(http)) return Results.Unauthorized();
    if (!users.TryGetValue(email.Trim().ToLowerInvariant(), out var user)) return Results.NotFound();
    user.ExpiresAt = request.ExpiresAt ?? (request.Hours != 0
        ? DateTimeOffset.UtcNow.AddHours(Math.Clamp(request.Hours, -87600, 87600))
        : DateTimeOffset.UtcNow.AddDays(Math.Clamp(request.Days, -3650, 3650)));
    Save();
    return Results.Ok(new { user.Email, user.ExpiresAt, active = user.ExpiresAt > DateTimeOffset.UtcNow });
});
app.MapPost("/api/admin/users/{email}/revoke", (string email, HttpRequest http) => {
    if (!IsAdmin(http)) return Results.Unauthorized();
    if (!users.TryGetValue(email.Trim().ToLowerInvariant(), out var user)) return Results.NotFound();
    user.ExpiresAt = DateTimeOffset.UtcNow; Save();
    foreach (var pair in tokens.Where(p => p.Value.Email.Equals(user.Email, StringComparison.OrdinalIgnoreCase))) tokens.TryRemove(pair.Key, out _);
    return Results.Ok(new { user.Email, user.ExpiresAt, active = false });
});
app.MapPost("/api/admin/users/{email}/reset-device", (string email, HttpRequest http) => {
    if (!IsAdmin(http)) return Results.Unauthorized();
    if (!users.TryGetValue(email.Trim().ToLowerInvariant(), out var user)) return Results.NotFound();
    user.DeviceId = null; Save();
    foreach (var pair in tokens.Where(p => p.Value.Email.Equals(user.Email, StringComparison.OrdinalIgnoreCase))) tokens.TryRemove(pair.Key, out _);
    return Results.Ok(new { user.Email, deviceLocked = false });
});
app.MapDelete("/api/admin/users/{email}", (string email, HttpRequest http) => {
    if (!IsAdmin(http)) return Results.Unauthorized();
    var normalized = email.Trim().ToLowerInvariant();
    if (!users.TryRemove(normalized, out var removed)) return Results.NotFound();
    foreach (var pair in tokens.Where(p => p.Value.Email.Equals(removed.Email, StringComparison.OrdinalIgnoreCase)))
        tokens.TryRemove(pair.Key, out _);
    if (!string.IsNullOrWhiteSpace(databaseUrl))
    {
        using var connection = new NpgsqlConnection(NormalizeConnectionString(databaseUrl));
        connection.Open();
        using var command = new NpgsqlCommand("DELETE FROM accounts WHERE email=$1", connection);
        command.Parameters.AddWithValue(normalized);
        command.ExecuteNonQuery();
    }
    else Save();
    return Results.Ok(new { removed = removed.Email });
});
app.MapPost("/api/admin/users/{email}/password", (string email, PasswordRequest request, HttpRequest http) => {
    if (!IsAdmin(http)) return Results.Unauthorized();
    if (request.Password.Length < 1 || !users.TryGetValue(email.Trim().ToLowerInvariant(), out var user)) return Results.BadRequest(new { message = "Tài khoản không tồn tại hoặc mật khẩu đang để trống." });
    user.PasswordHash = Hash(request.Password); Save();
    return Results.Ok(new { message = "Đã đặt lại mật khẩu." });
});
app.Run();

static string? NormalizeDevice(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
static bool DeviceMatches(User user, string? deviceId) => string.IsNullOrWhiteSpace(user.DeviceId) || user.DeviceId == NormalizeDevice(deviceId);
IResult Login(string email, string password, string? deviceId) {
    if (!users.TryGetValue(email, out var user) || user.PasswordHash != Hash(password)) return Results.Unauthorized();
    var normalizedDevice = NormalizeDevice(deviceId);
    if (string.IsNullOrWhiteSpace(normalizedDevice)) return Results.BadRequest(new { message = "Không nhận diện được máy đang đăng nhập." });
    if (!string.IsNullOrWhiteSpace(user.DeviceId) && user.DeviceId != normalizedDevice) return Results.Json(new { message = "Tài khoản này đã được đăng nhập trên máy khác. Hãy liên hệ admin để reset máy." }, statusCode: StatusCodes.Status403Forbidden);
    if (string.IsNullOrWhiteSpace(user.DeviceId)) { user.DeviceId = normalizedDevice; Save(); }
    foreach (var pair in tokens.Where(p => p.Value.Email.Equals(email, StringComparison.OrdinalIgnoreCase))) tokens.TryRemove(pair.Key, out _);
    var expiresAt = DateTimeOffset.UtcNow.AddDays(30);
    var token = CreateSignedToken(user, normalizedDevice, expiresAt);
    tokens[token] = new Session(email, expiresAt, normalizedDevice);
    return Results.Ok(new { token, valid = user.ExpiresAt > DateTimeOffset.UtcNow, email, expiresAt = user.ExpiresAt });
}
bool TryResolveSession(string? token, out Session session) {
    session = new Session("", DateTimeOffset.MinValue, null);
    if (string.IsNullOrWhiteSpace(token)) return false;
    if (!token.StartsWith("v2.", StringComparison.Ordinal) && tokens.TryGetValue(token, out var legacy)) { session = legacy; return true; }
    if (!token.StartsWith("v2.", StringComparison.Ordinal)) return false;
    var parts = token.Split('.', 3);
    if (parts.Length != 3) return false;
    SignedTokenPayload payload;
    try {
        var json = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
        payload = JsonSerializer.Deserialize<SignedTokenPayload>(json) ?? new("", "", 0);
    } catch { return false; }
    if (!users.TryGetValue(payload.Email, out var user)) return false;
    var expected = SignTokenPayload(parts[1], user);
    if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[2]))) return false;
    var expiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresUnix);
    if (expiresAt <= DateTimeOffset.UtcNow) return false;
    session = new Session(payload.Email, expiresAt, payload.DeviceId);
    return true;
}
string CreateSignedToken(User user, string deviceId, DateTimeOffset expiresAt) {
    var payload = new SignedTokenPayload(user.Email, deviceId, expiresAt.ToUnixTimeSeconds());
    var payloadJson = JsonSerializer.Serialize(payload);
    var payloadText = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
    return $"v2.{payloadText}.{SignTokenPayload(payloadText, user)}";
}
string SignTokenPayload(string payloadText, User user) {
    var key = Encoding.UTF8.GetBytes($"{adminKey}|{user.PasswordHash}");
    return Base64UrlEncode(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(payloadText)));
}
static string Base64UrlEncode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
static byte[] Base64UrlDecode(string value) {
    var base64 = value.Replace('-', '+').Replace('_', '/');
    base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
    return Convert.FromBase64String(base64);
}
record RegisterRequest(string Email, string Password, string? DeviceId = null, string? TrialDeviceId = null);
record TrialClaim(string DeviceKey, string AccountName, DateTimeOffset ClaimedAt);
record LoginRequest(string Email, string Password, string? DeviceId = null);
record ChangePasswordRequest(string? Token, string CurrentPassword, string NewPassword);
record CheckRequest(string? Token, string? DeviceId = null);
record ForgotRequest(string Email);
record ResetRequest(string Token, string Password);
record PasswordRequest(string Password);
record AdminCreateUserRequest(string Email, string Password, int Days = 0, double Hours = 0, DateTimeOffset? ExpiresAt = null);
record ExpiryRequest(int Days = 0, double Hours = 0, DateTimeOffset? ExpiresAt = null);
record Session(string Email, DateTimeOffset ExpiresAt, string? DeviceId);
record SignedTokenPayload(string Email, string DeviceId, long ExpiresUnix);
record ResetToken(string Email, DateTimeOffset ExpiresAt);
sealed class User(string email, string passwordHash, DateTimeOffset expiresAt, string? deviceId = null) { public string Email { get; set; } = email; public string PasswordHash { get; set; } = passwordHash; public DateTimeOffset ExpiresAt { get; set; } = expiresAt; public string? DeviceId { get; set; } = deviceId; }
