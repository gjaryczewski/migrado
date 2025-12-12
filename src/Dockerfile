# -------------------------------------------------------------------------
# Stage 1: Build the C# Application
# Use the SDK image to build and publish the console application.
# -------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

# Copy the C# project file and restore dependencies
# This layer is cached efficiently if project files don't change
COPY *.csproj .
RUN dotnet restore

# Copy the rest of the source code
COPY . .

# Publish the application in Release mode
# FIX: Clear the Windows-specific NuGet fallback package folders
ENV NUGET_FALLBACK_PACKAGE_FOLDERS=""
RUN dotnet publish -c Release -o /app/publish --no-restore

# -------------------------------------------------------------------------
# Stage 2: Create the Final Runtime Image
# Use a lighter runtime image for the final container.
# -------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/runtime:9.0 AS final
WORKDIR /app

# Copy the published output from the build stage
COPY --from=build /app/publish .

# Set the entry point to run the compiled application
ENTRYPOINT ["dotnet", "Mogrado.dll"]
# NOTE: Replace 'Mogrado.dll' with the actual name of your compiled DLL