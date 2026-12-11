# FixMyCity - Smart Civic Complaint System

FixMyCity is a local, full-stack civic issue reporting demo. Citizens can submit a photo, description, and optional GPS coordinates for issues such as potholes, garbage, broken streetlights, and water leaks. Reports receive tracking codes. User accounts can submit reports; the separately seeded administrator can review report details and photos, assign work, and update statuses.

## Technology

- C# and ASP.NET Core 10 minimal API
- MySQL 8.4 with Entity Framework Core
- HTML, CSS, and vanilla JavaScript
- Docker Compose for a separate, local MySQL database and application
- Optional Azure AI Vision image classification

## Run locally

Docker Desktop is required. A .NET SDK is not required because the API is built in Docker.

1. Open PowerShell in this folder.
2. Create `.env` from `.env.example` if needed. Set private values for `MYSQL_ROOT_PASSWORD` and `ADMIN_PASSWORD`; `.env` is ignored by Git and must not be published. Use strong, unique values outside a local demo.
3. Start the app:

   ```powershell
   docker compose up --build -d
   ```

4. Open [http://localhost:8081](http://localhost:8081).
5. Check API and database connectivity at [http://localhost:8081/api/health](http://localhost:8081/api/health).

The app creates the `fixmycity` database tables and adds any required role/photo columns at startup. MySQL data, including uploaded image bytes, is kept in the `fixmycity_mysql` Docker volume. Complaint photos are stored in the `Complaints` table and are only served by an admin-authorized API endpoint.

### Database connection and port troubleshooting

The correct port depends on where the MySQL client is running:

| Client | Host | Port | Database |
| --- | --- | ---: | --- |
| FixMyCity API container | `mysql` | `3306` | `fixmycity` |
| MySQL Workbench on Windows | `127.0.0.1` | `3307` | `fixmycity` |

Use the `root` username and the password configured as `MYSQL_ROOT_PASSWORD` in the local `.env` file. Do not change the API's internal `mysql:3306` address to `localhost`: inside the API container, `localhost` refers to that container, not the MySQL service.

If Workbench connects but cannot find `fixmycity`, check that its port is `3307`. Port `3306` on the Windows host may belong to a separate local MySQL installation and will not show the Docker database. Confirm the application connection with:

```powershell
docker compose ps
Invoke-RestMethod http://localhost:8081/api/health
```

The MySQL service should be healthy, and the health endpoint should return `{"status":"ok","database":"connected"}`.

## User and administrator access

- **Users** register through the app and can submit reports and track their status. Registration always assigns the `User` role.
- **Administrators** are bootstrapped from `ADMIN_EMAIL` and `ADMIN_PASSWORD` in the local `.env`. Configure these values locally and do not commit or share that file.
- The administrator sees the **Admin desk**, including citizen contact details and database-backed photos. Admin-only API endpoints enforce the `Admin` role; normal users cannot submit administrative updates or retrieve photos.
- On application startup, the configured administrator credentials are applied to that account. Change the local admin password in `.env` before using this outside a private demo.

Useful commands:

```powershell
docker compose ps
docker compose logs --tail 100 app
docker compose logs --tail 100 mysql
docker compose down
```

`docker compose down` stops the project without deleting the database. Do not use `docker compose down -v` unless you intend to delete its stored database.

## Test the main flow

1. Select **Create account** and enter your name, phone number, email, and a password of at least 8 characters. This creates a `User` account.
2. Sign in as a user and submit a category, description, and JPEG, PNG, or WebP photo up to 5 MB. Optionally share GPS coordinates.
3. Save the 12-character tracking code and check progress from **Track a report**.
4. Sign out, then sign in using the configured administrator email and password from `.env`.
5. In **Admin desk**, view the report, citizen contact information, and photo. Assign the issue and change its status.
6. Sign out and sign in as the user again to verify tracking reflects the administrator's update.

For a quick API check, use:

```powershell
Invoke-RestMethod http://localhost:8081/api/health
```

## Optional AI image classification

AI classification uses Azure AI Vision Image Analysis. Without credentials, reports still work and use the citizen-selected category.

Set `AZURE_VISION_ENDPOINT` and `AZURE_VISION_KEY` in `.env`, then restart the app:

```dotenv
AZURE_VISION_ENDPOINT=https://your-resource.cognitiveservices.azure.com
AZURE_VISION_KEY=your-local-development-key
```

The service's image tags are matched to civic issue categories. The result is a suggestion, not a guaranteed diagnosis; the selected category is used if no suitable tag is found or the AI service is unavailable.

## Demo security limitations

This project is intended for local development and demonstration, not production deployment. Account passwords are hashed, the sign-in cookie is HTTP-only, and user/admin actions are role-restricted. Admin photos are stored as MySQL `LONGBLOB` data and are not exposed through public report APIs. Before production, add password recovery, account verification, admin provisioning suitable for deployment, upload scanning, retention controls, HTTPS, rate limiting, and production-grade secrets management. The seeded local admin credentials and MySQL root account are development-only.
