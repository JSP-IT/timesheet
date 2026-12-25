# Dependency licences

JSP-Timesheet is released under the [MIT licence](../LICENSE). `scripts/check-licenses.cs` checks every NuGet package
in the lock files, direct and transitive, against these permissive licences, and CI runs it: MIT, Apache-2.0,
BSD-2-Clause, BSD-3-Clause, PostgreSQL, ISC and MS-PL.

## In the application

| Package | Licence |
| --- | --- |
| .NET and ASP.NET Core 10 | MIT |
| Microsoft.AspNetCore.Authentication.OpenIdConnect and .JwtBearer, with Microsoft.IdentityModel | MIT |
| Microsoft.EntityFrameworkCore.Sqlite | MIT; SQLitePCLRaw is Apache-2.0, and SQLite itself is in the public domain |
| Npgsql.EntityFrameworkCore.PostgreSQL and Npgsql | PostgreSQL |
| PDFsharp-MigraDoc 6.2.4 | MIT. **6.5.0 and later are AGPL-3.0-only and must not be used.** |
| Lato font, in the PDF reports | SIL Open Font License 1.1, in `src/Timesheet/Fonts/OFL.txt`; not covered by the script |

The Docker image is based on Microsoft's chiseled `aspnet` image, whose Ubuntu packages have their own licences.

## Only for building and testing

| Package | Licence |
| --- | --- |
| Microsoft.EntityFrameworkCore.Design, dotnet-ef, Microsoft.AspNetCore.Mvc.Testing | MIT |
| Microsoft.Playwright | MIT; drives an installed browser, none is included |
| xunit.v3 | Apache-2.0 |
