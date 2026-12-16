# syntax=docker/dockerfile:1

# ---- build -------------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /src
COPY HtmlToPdf.slnx ./
COPY src/HtmlToPdf.Core/HtmlToPdf.Core.csproj src/HtmlToPdf.Core/
COPY src/HtmlToPdf.Api/HtmlToPdf.Api.csproj src/HtmlToPdf.Api/
RUN dotnet restore src/HtmlToPdf.Api/HtmlToPdf.Api.csproj
COPY src/ src/
RUN dotnet publish src/HtmlToPdf.Api/HtmlToPdf.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# ---- browser -----------------------------------------------------------------------------------------
# chrome-headless-shell is the stripped-down headless build of Chrome (no UI code, ~half the size of full
# Chrome). The version is pinned to the one PuppeteerSharp is tested against.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS browser
ARG CHROME_VERSION=159.0.8154.59
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl unzip ca-certificates \
 && curl -fsSL -o /tmp/chrome.zip \
      "https://storage.googleapis.com/chrome-for-testing-public/${CHROME_VERSION}/linux64/chrome-headless-shell-linux64.zip" \
 && unzip -q /tmp/chrome.zip -d /opt \
 && mv /opt/chrome-headless-shell-linux64 /opt/chrome \
 && rm /tmp/chrome.zip

# ---- runtime -----------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
# Shared libraries chrome-headless-shell needs, plus a basic set of fonts (Arial/Helvetica/Times metrics
# via Liberation, DejaVu for wide Unicode coverage). Add more font packages here if your pages need them.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      ca-certificates libnss3 libnspr4 libatk1.0-0t64 libatk-bridge2.0-0t64 libatspi2.0-0t64 libcups2t64 \
      libdrm2 libdbus-1-3 libexpat1 libgbm1 libglib2.0-0t64 libpango-1.0-0 libcairo2 libasound2t64 \
      libx11-6 libxcb1 libxcomposite1 libxdamage1 libxext6 libxfixes3 libxkbcommon0 libxrandr2 libxshmfence1 \
      fonts-liberation fonts-dejavu-core fontconfig tini \
 && rm -rf /var/lib/apt/lists/*

COPY --from=browser /opt/chrome /opt/chrome
COPY --from=build /app /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    HtmlToPdf__ExecutablePath=/opt/chrome/chrome-headless-shell \
    DOTNET_gcServer=1 \
    DOTNET_GCConserveMemory=5 \
    HOME=/tmp

WORKDIR /app
USER $APP_UID
EXPOSE 8080
# tini reaps Chrome's helper processes so they never pile up as zombies.
ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "HtmlToPdf.Api.dll"]
