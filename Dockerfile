# Verifies the whole solution (Parts 1-4) builds and every test passes.
# This repo is assessment/library/test code with no long-lived app to run,
# so `docker build .` succeeding *is* the deliverable - it fails the build
# if `dotnet test` fails.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS test

WORKDIR /src

# Copy just the solution + project files first so `dotnet restore` is
# cached across rebuilds that only change .cs source, not dependencies.
COPY Speedship.slnx ./
COPY src/RapidPost.Carrier/RapidPost.Carrier.csproj src/RapidPost.Carrier/
COPY src/Speedship.Carrier/Speedship.Carrier.csproj src/Speedship.Carrier/
COPY src/Zineps.Auth/Zineps.Auth.csproj src/Zineps.Auth/
COPY src/Zineps.Carriers/Zineps.Carriers.csproj src/Zineps.Carriers/
COPY src/Zineps.Composition/Zineps.Composition.csproj src/Zineps.Composition/
COPY src/Zineps.Reconciliation/Zineps.Reconciliation.csproj src/Zineps.Reconciliation/
COPY tests/RapidPost.Carrier.Tests/RapidPost.Carrier.Tests.csproj tests/RapidPost.Carrier.Tests/
COPY tests/Speedship.Carrier.Tests/Speedship.Carrier.Tests.csproj tests/Speedship.Carrier.Tests/
COPY tests/Zineps.Auth.Tests/Zineps.Auth.Tests.csproj tests/Zineps.Auth.Tests/
COPY tests/Zineps.Composition.Tests/Zineps.Composition.Tests.csproj tests/Zineps.Composition.Tests/
COPY tests/Zineps.Reconciliation.Tests/Zineps.Reconciliation.Tests.csproj tests/Zineps.Reconciliation.Tests/

RUN dotnet restore Speedship.slnx

COPY . .

RUN dotnet build Speedship.slnx --no-restore -c Release
RUN dotnet test Speedship.slnx --no-build -c Release
