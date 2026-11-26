FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ClockifyAssistant.slnx ./
COPY src/ClockifyAssistant.Domain/*.csproj src/ClockifyAssistant.Domain/
COPY src/ClockifyAssistant.Application/*.csproj src/ClockifyAssistant.Application/
COPY src/ClockifyAssistant.Infrastructure/*.csproj src/ClockifyAssistant.Infrastructure/
COPY src/ClockifyAssistant.Host/*.csproj src/ClockifyAssistant.Host/
RUN dotnet restore src/ClockifyAssistant.Host/ClockifyAssistant.Host.csproj
COPY src/ src/
RUN dotnet publish src/ClockifyAssistant.Host/ClockifyAssistant.Host.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# libgssapi-krb5-2: Npgsql probes for Kerberos at startup; without it the runtime logs a noisy (harmless) error.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
# The base image already listens on ASPNETCORE_HTTP_PORTS=8080.
ENV DOTNET_gcServer=0 \
    TZ=Europe/Riga
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "ClockifyAssistant.Host.dll"]
