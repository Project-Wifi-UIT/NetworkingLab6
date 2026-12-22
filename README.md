# NetworkingLab6

Open [ClinicSystem.sln](ClinicSystem/ClinicSystem.sln) on Windows with .NET 10. See the [clinic setup, verification and queue rules](ClinicSystem/README.md).

```powershell
Set-Location ClinicSystem
dotnet build ClinicSystem.sln
dotnet run --project Server
```

Run `dotnet run --project Client` in a second terminal from the same directory.

Team resources are in [tasks](tasks/) and [prompts](prompts/). Use synthetic data only.
