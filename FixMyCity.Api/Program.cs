using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Set ConnectionStrings__Default.");

builder.Services.AddDbContext<FixMyCityDbContext>(options =>
    options.UseMySQL(connectionString));
builder.Services.AddScoped<IPasswordHasher<CitizenAccount>, PasswordHasher<CitizenAccount>>();
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "FixMyCity.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
builder.Services.AddHttpClient<IImageClassifier, AzureVisionImageClassifier>(client =>
    client.Timeout = TimeSpan.FromSeconds(8));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<FixMyCityDbContext>();
    await db.Database.EnsureCreatedAsync();
    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS `CitizenAccounts` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `Name` varchar(120) NOT NULL,
            `PhoneNumber` varchar(32) NOT NULL,
            `Email` varchar(254) NOT NULL,
            `NormalizedEmail` varchar(254) NOT NULL,
            `PasswordHash` varchar(512) NOT NULL,
            `Role` varchar(20) NOT NULL DEFAULT 'User',
            `CreatedAt` datetime(6) NOT NULL,
            PRIMARY KEY (`Id`),
            UNIQUE INDEX `IX_CitizenAccounts_NormalizedEmail` (`NormalizedEmail`)
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureColumnExistsAsync(db, "CitizenAccounts", "Role");
    await EnsureColumnExistsAsync(db, "Complaints", "CitizenPhoneNumber");
    await EnsureColumnExistsAsync(db, "Complaints", "PhotoData");
    await EnsureColumnExistsAsync(db, "Complaints", "PhotoContentType");
    await db.Database.ExecuteSqlRawAsync("ALTER TABLE `Complaints` MODIFY COLUMN `PhotoUrl` varchar(500) NULL;");

    var adminEmail = builder.Configuration["Admin:Email"]?.Trim();
    var adminPassword = builder.Configuration["Admin:Password"];
    if (string.IsNullOrWhiteSpace(adminEmail) != string.IsNullOrWhiteSpace(adminPassword))
        throw new InvalidOperationException("Set both Admin__Email and Admin__Password to seed the administrator.");

    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
    {
        if (adminEmail.Length > 254 || !new EmailAddressAttribute().IsValid(adminEmail) ||
            adminPassword.Length < 16 || adminPassword.Length > 128)
            throw new InvalidOperationException("The administrator email must be valid and the password must be 16-128 characters.");

        var normalizedEmail = adminEmail.ToUpperInvariant();
        var administrator = await db.CitizenAccounts.SingleOrDefaultAsync(
            account => account.NormalizedEmail == normalizedEmail);
        var isNewAdministrator = administrator is null;
        administrator ??= new CitizenAccount
        {
            CreatedAt = DateTime.UtcNow
        };
        administrator.Name = builder.Configuration["Admin:Name"]?.Trim() is { Length: > 0 } adminName
            ? adminName
            : "FixMyCity Administrator";
        administrator.PhoneNumber = builder.Configuration["Admin:PhoneNumber"]?.Trim() ?? "0000000000";
        administrator.Email = adminEmail;
        administrator.NormalizedEmail = normalizedEmail;
        administrator.Role = "Admin";
        administrator.PasswordHash = scope.ServiceProvider
            .GetRequiredService<IPasswordHasher<CitizenAccount>>()
            .HashPassword(administrator, adminPassword);
        if (isNewAdministrator)
            db.CitizenAccounts.Add(administrator);
        await db.SaveChangesAsync();
    }
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});
app.UseStaticFiles();

app.MapGet("/api/health", async (FixMyCityDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "ok", database = "connected" })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

app.MapPost("/api/auth/register", async (
    RegisterRequest request,
    FixMyCityDbContext db,
    IPasswordHasher<CitizenAccount> passwordHasher,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    var name = request.Name?.Trim() ?? "";
    var phoneNumber = request.PhoneNumber?.Trim() ?? "";
    var email = request.Email?.Trim() ?? "";
    var password = request.Password ?? "";

    if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
        return Results.BadRequest(new { message = "Enter your name (up to 120 characters)." });
    if (phoneNumber.Length > 32 ||
        !Regex.IsMatch(phoneNumber, @"^\+?[\d\s()-]{7,32}$") ||
        phoneNumber.Count(char.IsDigit) < 7)
        return Results.BadRequest(new { message = "Enter a valid phone number with at least 7 digits." });
    if (email.Length > 254 || !new EmailAddressAttribute().IsValid(email))
        return Results.BadRequest(new { message = "Enter a valid email address." });
    if (password.Length < 8 || password.Length > 128)
        return Results.BadRequest(new { message = "Your password must be between 8 and 128 characters." });

    var normalizedEmail = email.ToUpperInvariant();
    if (await db.CitizenAccounts.AnyAsync(
            account => account.NormalizedEmail == normalizedEmail,
            cancellationToken))
        return Results.Conflict(new { message = "An account with this email already exists. Sign in instead." });

    var account = new CitizenAccount
    {
        Name = name,
        PhoneNumber = phoneNumber,
        Email = email,
        NormalizedEmail = normalizedEmail,
        Role = "User",
        CreatedAt = DateTime.UtcNow
    };
    account.PasswordHash = passwordHasher.HashPassword(account, password);
    db.CitizenAccounts.Add(account);
    await db.SaveChangesAsync(cancellationToken);
    await SignInAccountAsync(context, account);

    return Results.Created("/api/auth/me", ToAccountResponse(account));
});

app.MapPost("/api/auth/login", async (
    LoginRequest request,
    FixMyCityDbContext db,
    IPasswordHasher<CitizenAccount> passwordHasher,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    var email = request.Email?.Trim() ?? "";
    var password = request.Password ?? "";
    var account = await db.CitizenAccounts.SingleOrDefaultAsync(
        item => item.NormalizedEmail == email.ToUpperInvariant(),
        cancellationToken);

    if (account is null)
        return Results.Unauthorized();

    var verification = passwordHasher.VerifyHashedPassword(account, account.PasswordHash, password);
    if (verification == PasswordVerificationResult.Failed)
        return Results.Json(new { message = "Email or password is incorrect." }, statusCode: StatusCodes.Status401Unauthorized);
    if (verification == PasswordVerificationResult.SuccessRehashNeeded)
    {
        account.PasswordHash = passwordHasher.HashPassword(account, password);
        await db.SaveChangesAsync(cancellationToken);
    }

    await SignInAccountAsync(context, account);
    return Results.Ok(ToAccountResponse(account));
});

app.MapGet("/api/auth/me", async (
    HttpContext context,
    FixMyCityDbContext db,
    CancellationToken cancellationToken) =>
{
    if (!int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
        return Results.Ok(new { authenticated = false });

    var account = await db.CitizenAccounts
        .AsNoTracking()
        .SingleOrDefaultAsync(item => item.Id == accountId, cancellationToken);
    return account is null
        ? Results.Ok(new { authenticated = false })
        : Results.Ok(new { authenticated = true, account = ToAccountResponse(account) });
});

app.MapGet("/api/auth/csrf", (HttpContext context, IAntiforgery antiforgery) =>
{
    var tokens = antiforgery.GetAndStoreTokens(context);
    return Results.Ok(new { token = tokens.RequestToken });
}).RequireAuthorization();

app.MapPost("/api/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await ValidateAntiforgeryTokenAsync(antiforgery, context))
        return Results.BadRequest(new { message = "Refresh the page and try signing out again." });

    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
}).RequireAuthorization();

app.MapGet("/api/complaints", async (FixMyCityDbContext db, CancellationToken cancellationToken) =>
{
    var complaints = await db.Complaints
        .AsNoTracking()
        .OrderByDescending(complaint => complaint.CreatedAt)
        .Select(complaint => new ComplaintResponse(
            complaint.TrackingCode,
            complaint.Category,
            complaint.Description,
            complaint.Address,
            complaint.Latitude,
            complaint.Longitude,
            null,
            complaint.Status,
            complaint.AssignedTo,
            complaint.AiClassification,
            complaint.AiConfidence,
            complaint.AiClassificationStatus,
            complaint.CreatedAt,
            complaint.UpdatedAt))
        .ToListAsync(cancellationToken);

    return Results.Ok(complaints);
});

app.MapGet("/api/complaints/track/{trackingCode}", async (
    string trackingCode,
    FixMyCityDbContext db,
    CancellationToken cancellationToken) =>
{
    var complaint = await db.Complaints
        .AsNoTracking()
        .Where(item => item.TrackingCode == trackingCode.ToUpperInvariant())
        .Select(item => new ComplaintResponse(
            item.TrackingCode,
            item.Category,
            item.Description,
            item.Address,
            item.Latitude,
            item.Longitude,
            null,
            item.Status,
            item.AssignedTo,
            item.AiClassification,
            item.AiConfidence,
            item.AiClassificationStatus,
            item.CreatedAt,
            item.UpdatedAt))
        .SingleOrDefaultAsync(cancellationToken);

    return complaint is null ? Results.NotFound() : Results.Ok(complaint);
});

var adminApi = app.MapGroup("/api/admin")
    .RequireAuthorization(policy => policy.RequireRole("Admin"));

adminApi.MapGet("/complaints", async (
    FixMyCityDbContext db,
    CancellationToken cancellationToken) =>
{
    var complaints = await db.Complaints
        .AsNoTracking()
        .OrderByDescending(complaint => complaint.CreatedAt)
        .Select(complaint => new
        {
            complaint.TrackingCode,
            complaint.CitizenName,
            complaint.Email,
            complaint.CitizenPhoneNumber,
            complaint.Category,
            complaint.Description,
            complaint.Address,
            complaint.Latitude,
            complaint.Longitude,
            HasPhoto = complaint.PhotoData != null,
            complaint.Status,
            complaint.AssignedTo,
            complaint.AiClassification,
            complaint.AiConfidence,
            complaint.AiClassificationStatus,
            complaint.CreatedAt,
            complaint.UpdatedAt
        })
        .ToListAsync(cancellationToken);

    return Results.Ok(complaints.Select(complaint => new AdminComplaintResponse(
        complaint.TrackingCode,
        complaint.CitizenName,
        complaint.Email,
        complaint.CitizenPhoneNumber,
        complaint.Category,
        complaint.Description,
        complaint.Address,
        complaint.Latitude,
        complaint.Longitude,
        complaint.HasPhoto ? $"/api/admin/complaints/{complaint.TrackingCode}/photo" : null,
        complaint.Status,
        complaint.AssignedTo,
        complaint.AiClassification,
        complaint.AiConfidence,
        complaint.AiClassificationStatus,
        complaint.CreatedAt,
        complaint.UpdatedAt)));
});

adminApi.MapGet("/complaints/{trackingCode}/photo", async (
    string trackingCode,
    FixMyCityDbContext db,
    CancellationToken cancellationToken) =>
{
    var photo = await db.Complaints
        .AsNoTracking()
        .Where(complaint => complaint.TrackingCode == trackingCode.ToUpperInvariant())
        .Select(complaint => new { complaint.PhotoData, complaint.PhotoContentType })
        .SingleOrDefaultAsync(cancellationToken);

    return photo?.PhotoData is null || string.IsNullOrWhiteSpace(photo.PhotoContentType)
        ? Results.NotFound()
        : Results.File(photo.PhotoData, photo.PhotoContentType);
});

app.MapPost("/api/complaints", async (
    [FromForm] CreateComplaintForm form,
    FixMyCityDbContext db,
    IImageClassifier imageClassifier,
    HttpContext context,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var categories = new[] { "Pothole", "Garbage", "Broken streetlight", "Water leakage", "Other" };
    var citizenName = context.User.FindFirstValue(ClaimTypes.Name);
    var email = context.User.FindFirstValue(ClaimTypes.Email);
    var phoneNumber = context.User.FindFirstValue(ClaimTypes.MobilePhone);
    if (string.IsNullOrWhiteSpace(citizenName) || string.IsNullOrWhiteSpace(email))
        return Results.Unauthorized();
    if (!categories.Contains(form.Category, StringComparer.OrdinalIgnoreCase))
        return Results.BadRequest(new { message = "Choose a valid complaint category." });
    if (string.IsNullOrWhiteSpace(form.Description) || form.Description.Length > 2000)
        return Results.BadRequest(new { message = "Describe the issue (up to 2,000 characters)." });
    if (form.Address?.Length > 500)
        return Results.BadRequest(new { message = "The location description must be under 500 characters." });
    if ((form.Latitude is null) != (form.Longitude is null) ||
        (form.Latitude is not null && (form.Latitude < -90 || form.Latitude > 90)) ||
        (form.Longitude is not null && (form.Longitude < -180 || form.Longitude > 180)))
        return Results.BadRequest(new { message = "Provide a valid latitude and longitude pair." });

    var photo = form.Photo;
    if (photo is null || photo.Length == 0)
        return Results.BadRequest(new { message = "Attach a photo of the issue." });
    if (photo.Length > 5 * 1024 * 1024)
        return Results.BadRequest(new { message = "The photo must be 5 MB or smaller." });

    var extension = photo.ContentType.ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => null
    };
    if (extension is null)
        return Results.BadRequest(new { message = "Use a JPEG, PNG, or WebP image." });

    var classification = await imageClassifier.ClassifyAsync(photo, cancellationToken);
    if (classification.Status == "unavailable")
        logger.LogWarning("AI image classification was unavailable; using the citizen-selected category.");

    await using var photoStream = new MemoryStream();
    await photo.CopyToAsync(photoStream, cancellationToken);

    var complaint = new Complaint
    {
        TrackingCode = await CreateTrackingCodeAsync(db, cancellationToken),
        CitizenName = citizenName,
        Email = email,
        CitizenPhoneNumber = phoneNumber,
        Category = classification.Category ?? categories.First(
            category => string.Equals(category, form.Category, StringComparison.OrdinalIgnoreCase)),
        Description = form.Description.Trim(),
        Address = string.IsNullOrWhiteSpace(form.Address) ? null : form.Address.Trim(),
        Latitude = form.Latitude,
        Longitude = form.Longitude,
        PhotoData = photoStream.ToArray(),
        PhotoContentType = photo.ContentType,
        Status = "Submitted",
        AiClassification = classification.Category,
        AiConfidence = classification.Confidence,
        AiClassificationStatus = classification.Status,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    db.Complaints.Add(complaint);
    await db.SaveChangesAsync(cancellationToken);

    return Results.Created(
        $"/api/complaints/track/{complaint.TrackingCode}",
        new
        {
            complaint = ToResponse(complaint),
            classificationMessage = classification.Message
        });
}).RequireAuthorization(policy => policy.RequireRole("User"));

app.MapPut("/api/complaints/{trackingCode}/assignment", async (
    string trackingCode,
    AssignmentRequest request,
    FixMyCityDbContext db,
    IAntiforgery antiforgery,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!await ValidateAntiforgeryTokenAsync(antiforgery, context))
        return Results.BadRequest(new { message = "Refresh the page and try this update again." });
    if (string.IsNullOrWhiteSpace(request.AssignedTo) || request.AssignedTo.Length > 120)
        return Results.BadRequest(new { message = "Enter an authority contact name (up to 120 characters)." });

    var complaint = await db.Complaints.SingleOrDefaultAsync(
        item => item.TrackingCode == trackingCode.ToUpperInvariant(),
        cancellationToken);
    if (complaint is null)
        return Results.NotFound();

    complaint.AssignedTo = request.AssignedTo.Trim();
    if (complaint.Status == "Submitted")
        complaint.Status = "Assigned";
    complaint.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync(cancellationToken);

    return Results.Ok(ToResponse(complaint));
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPatch("/api/complaints/{trackingCode}/status", async (
    string trackingCode,
    StatusUpdateRequest request,
    FixMyCityDbContext db,
    IAntiforgery antiforgery,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!await ValidateAntiforgeryTokenAsync(antiforgery, context))
        return Results.BadRequest(new { message = "Refresh the page and try this update again." });
    var allowedStatuses = new[] { "Submitted", "Assigned", "In progress", "Resolved" };
    var status = allowedStatuses.FirstOrDefault(
        item => string.Equals(item, request.Status, StringComparison.OrdinalIgnoreCase));
    if (status is null)
        return Results.BadRequest(new { message = "Choose Submitted, Assigned, In progress, or Resolved." });

    var complaint = await db.Complaints.SingleOrDefaultAsync(
        item => item.TrackingCode == trackingCode.ToUpperInvariant(),
        cancellationToken);
    if (complaint is null)
        return Results.NotFound();

    complaint.Status = status;
    complaint.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync(cancellationToken);

    return Results.Ok(ToResponse(complaint));
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapFallbackToFile("index.html");
app.Run();

static Task SignInAccountAsync(HttpContext context, CitizenAccount account)
{
    var claims = new[]
    {
        new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
        new Claim(ClaimTypes.Name, account.Name),
            new Claim(ClaimTypes.Email, account.Email),
            new Claim(ClaimTypes.MobilePhone, account.PhoneNumber),
            new Claim(ClaimTypes.Role, account.Role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    return context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity));
}

static async Task EnsureColumnExistsAsync(
    FixMyCityDbContext db,
    string tableName,
    string columnName)
{
    await db.Database.OpenConnectionAsync();
    var connection = db.Database.GetDbConnection();
    bool columnExists;
    try
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = @tableName
              AND COLUMN_NAME = @columnName
            """;
        var tableParameter = command.CreateParameter();
        tableParameter.ParameterName = "@tableName";
        tableParameter.Value = tableName;
        command.Parameters.Add(tableParameter);
        var columnParameter = command.CreateParameter();
        columnParameter.ParameterName = "@columnName";
        columnParameter.Value = columnName;
        command.Parameters.Add(columnParameter);
        columnExists = Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }
    finally
    {
        await db.Database.CloseConnectionAsync();
    }

    if (columnExists)
        return;

    var alterStatement = (tableName, columnName) switch
    {
        ("CitizenAccounts", "Role") =>
            "ALTER TABLE `CitizenAccounts` ADD COLUMN `Role` varchar(20) NOT NULL DEFAULT 'User';",
        ("Complaints", "CitizenPhoneNumber") =>
            "ALTER TABLE `Complaints` ADD COLUMN `CitizenPhoneNumber` varchar(32) NULL;",
        ("Complaints", "PhotoData") =>
            "ALTER TABLE `Complaints` ADD COLUMN `PhotoData` longblob NULL;",
        ("Complaints", "PhotoContentType") =>
            "ALTER TABLE `Complaints` ADD COLUMN `PhotoContentType` varchar(80) NULL;",
        _ => throw new InvalidOperationException($"Unsupported database column {tableName}.{columnName}.")
    };
    await db.Database.ExecuteSqlRawAsync(alterStatement);
}

static async Task<bool> ValidateAntiforgeryTokenAsync(IAntiforgery antiforgery, HttpContext context)
{
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        return true;
    }
    catch (AntiforgeryValidationException)
    {
        return false;
    }
}

static AccountResponse ToAccountResponse(CitizenAccount account) =>
    new(account.Name, account.Email, account.PhoneNumber, account.Role);

static ComplaintResponse ToResponse(Complaint complaint) => new(
    complaint.TrackingCode,
    complaint.Category,
    complaint.Description,
    complaint.Address,
    complaint.Latitude,
    complaint.Longitude,
    null,
    complaint.Status,
    complaint.AssignedTo,
    complaint.AiClassification,
    complaint.AiConfidence,
    complaint.AiClassificationStatus,
    complaint.CreatedAt,
    complaint.UpdatedAt);

static async Task<string> CreateTrackingCodeAsync(
    FixMyCityDbContext db,
    CancellationToken cancellationToken)
{
    string code;
    do
    {
        code = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
    }
    while (await db.Complaints.AnyAsync(item => item.TrackingCode == code, cancellationToken));

    return code;
}

public sealed class CreateComplaintForm
{
    [FromForm(Name = "category")]
    public string Category { get; set; } = "";

    [FromForm(Name = "description")]
    public string Description { get; set; } = "";

    [FromForm(Name = "address")]
    public string? Address { get; set; }

    [FromForm(Name = "latitude")]
    public double? Latitude { get; set; }

    [FromForm(Name = "longitude")]
    public double? Longitude { get; set; }

    [FromForm(Name = "photo")]
    public IFormFile? Photo { get; set; }
}

public sealed record AssignmentRequest(string AssignedTo);
public sealed record StatusUpdateRequest(string Status);
public sealed record ComplaintResponse(
    string TrackingCode,
    string Category,
    string Description,
    string? Address,
    double? Latitude,
    double? Longitude,
    string? PhotoUrl,
    string Status,
    string? AssignedTo,
    string? AiClassification,
    double? AiConfidence,
    string AiClassificationStatus,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record AdminComplaintResponse(
    string TrackingCode,
    string CitizenName,
    string Email,
    string? PhoneNumber,
    string Category,
    string Description,
    string? Address,
    double? Latitude,
    double? Longitude,
    string? PhotoUrl,
    string Status,
    string? AssignedTo,
    string? AiClassification,
    double? AiConfidence,
    string AiClassificationStatus,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed class Complaint
{
    public int Id { get; set; }
    public string TrackingCode { get; set; } = "";
    public string CitizenName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string? CitizenPhoneNumber { get; set; }
    public string? Address { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? PhotoUrl { get; set; }
    public byte[]? PhotoData { get; set; }
    public string? PhotoContentType { get; set; }
    public string Status { get; set; } = "Submitted";
    public string? AssignedTo { get; set; }
    public string? AiClassification { get; set; }
    public double? AiConfidence { get; set; }
    public string AiClassificationStatus { get; set; } = "not_configured";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed record RegisterRequest(string? Name, string? PhoneNumber, string? Email, string? Password);
public sealed record LoginRequest(string? Email, string? Password);
public sealed record AccountResponse(string Name, string Email, string PhoneNumber, string Role);

public sealed class CitizenAccount
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string PhoneNumber { get; set; } = "";
    public string Email { get; set; } = "";
    public string NormalizedEmail { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = "User";
    public DateTime CreatedAt { get; set; }
}

public sealed class FixMyCityDbContext(DbContextOptions<FixMyCityDbContext> options)
    : DbContext(options)
{
    public DbSet<Complaint> Complaints => Set<Complaint>();
    public DbSet<CitizenAccount> CitizenAccounts => Set<CitizenAccount>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var complaint = modelBuilder.Entity<Complaint>();
        complaint.HasKey(item => item.Id);
        complaint.HasIndex(item => item.TrackingCode).IsUnique();
        complaint.Property(item => item.TrackingCode).HasMaxLength(12).IsRequired();
        complaint.Property(item => item.CitizenName).HasMaxLength(120).IsRequired();
        complaint.Property(item => item.Email).HasMaxLength(254).IsRequired();
        complaint.Property(item => item.Category).HasMaxLength(60).IsRequired();
        complaint.Property(item => item.Description).HasMaxLength(2000).IsRequired();
        complaint.Property(item => item.CitizenPhoneNumber).HasMaxLength(32);
        complaint.Property(item => item.Address).HasMaxLength(500);
        complaint.Property(item => item.PhotoUrl).HasMaxLength(500);
        complaint.Property(item => item.PhotoData).HasColumnType("longblob");
        complaint.Property(item => item.PhotoContentType).HasMaxLength(80);
        complaint.Property(item => item.Status).HasMaxLength(24).IsRequired();
        complaint.Property(item => item.AssignedTo).HasMaxLength(120);
        complaint.Property(item => item.AiClassification).HasMaxLength(60);
        complaint.Property(item => item.AiClassificationStatus).HasMaxLength(24).IsRequired();

        var account = modelBuilder.Entity<CitizenAccount>();
        account.HasKey(item => item.Id);
        account.HasIndex(item => item.NormalizedEmail).IsUnique();
        account.Property(item => item.Name).HasMaxLength(120).IsRequired();
        account.Property(item => item.PhoneNumber).HasMaxLength(32).IsRequired();
        account.Property(item => item.Email).HasMaxLength(254).IsRequired();
        account.Property(item => item.NormalizedEmail).HasMaxLength(254).IsRequired();
        account.Property(item => item.PasswordHash).HasMaxLength(512).IsRequired();
        account.Property(item => item.Role).HasMaxLength(20).IsRequired();
    }
}

public sealed record ImageClassification(string? Category, double? Confidence, string Status, string Message);

public interface IImageClassifier
{
    Task<ImageClassification> ClassifyAsync(IFormFile image, CancellationToken cancellationToken);
}

public sealed class AzureVisionImageClassifier(
    HttpClient httpClient,
    IConfiguration configuration,
    ILogger<AzureVisionImageClassifier> logger) : IImageClassifier
{
    private static readonly string[] Categories =
    [
        "Pothole", "Garbage", "Broken streetlight", "Water leakage"
    ];

    public async Task<ImageClassification> ClassifyAsync(
        IFormFile image,
        CancellationToken cancellationToken)
    {
        var endpoint = configuration["AzureVision:Endpoint"];
        var key = configuration["AzureVision:Key"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
            return new(null, null, "not_configured", "AI image classification is not configured; your selected category will be used.");

        try
        {
            var baseUri = new Uri(endpoint.TrimEnd('/') + "/");
            var requestUri = new Uri(
                baseUri,
                "computervision/imageanalysis:analyze?api-version=2024-02-01&features=tags,caption");
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
            request.Headers.Add("Ocp-Apim-Subscription-Key", key);
            await using var stream = image.OpenReadStream();
            request.Content = new StreamContent(stream);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(image.ContentType);

            using var response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);

            var tags = ReadTags(json.RootElement);
            var match = tags
                .Select(tag => (Category: MatchCategory(tag.Name), tag.Confidence))
                .Where(tag => tag.Category is not null)
                .OrderByDescending(tag => tag.Confidence)
                .FirstOrDefault();

            if (match.Category is null || match.Confidence < 0.4)
                return new(null, null, "no_match", "AI did not identify a civic issue confidently; your selected category will be used.");

            return new(
                match.Category,
                match.Confidence,
                "classified",
                $"AI suggested {match.Category} ({match.Confidence:P0} confidence).");
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning("Azure AI Vision request failed: {Message}", exception.Message);
            return new(null, null, "unavailable", "AI classification is temporarily unavailable; your selected category will be used.");
        }
        catch (JsonException exception)
        {
            logger.LogWarning("Azure AI Vision returned an unreadable response: {Message}", exception.Message);
            return new(null, null, "unavailable", "AI classification returned an invalid response; your selected category will be used.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(null, null, "unavailable", "AI classification timed out; your selected category will be used.");
        }
    }

    private static IEnumerable<(string Name, double Confidence)> ReadTags(JsonElement root)
    {
        if (!root.TryGetProperty("tagsResult", out var tagsResult) ||
            !tagsResult.TryGetProperty("values", out var values) ||
            values.ValueKind != JsonValueKind.Array)
            return [];

        return values.EnumerateArray()
            .Where(item => item.TryGetProperty("name", out _) &&
                           item.TryGetProperty("confidence", out _))
            .Select(item => (
                item.GetProperty("name").GetString() ?? "",
                item.GetProperty("confidence").GetDouble()))
            .ToArray();
    }

    private static string? MatchCategory(string label)
    {
        var normalized = label.Trim().ToLowerInvariant();
        return Categories.FirstOrDefault(category => category switch
        {
            "Pothole" => normalized.Contains("pothole") || normalized == "road damage",
            "Garbage" => normalized.Contains("garbage") || normalized.Contains("trash") ||
                         normalized.Contains("litter") || normalized.Contains("rubbish") ||
                         normalized == "waste",
            "Broken streetlight" => normalized.Contains("streetlight") ||
                                    normalized.Contains("street light") ||
                                    normalized.Contains("lamp post") ||
                                    normalized.Contains("lamppost"),
            "Water leakage" => normalized.Contains("water leak") ||
                               normalized.Contains("leaking pipe") ||
                               normalized.Contains("water pipe"),
            _ => false
        });
    }
}
