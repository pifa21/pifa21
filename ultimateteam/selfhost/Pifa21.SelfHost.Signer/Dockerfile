# PIFA 21 self-host launch signer (selfhost/README.md). Build from ultimateteam/selfhost/:
#   docker build -f Pifa21.SelfHost.Signer/Dockerfile -t pifa21/selfhost-signer .
# Its private key and players.json live in the /data volume, never in the image.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY Pifa21.SelfHost.Signer/ Pifa21.SelfHost.Signer/
RUN dotnet publish Pifa21.SelfHost.Signer/Pifa21.SelfHost.Signer.csproj -c Release -r linux-x64 --self-contained false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ /app/
RUN mkdir -p /data && chown app:app /data
# ASPNETCORE_HTTP_PORTS is cleared: SIGNER_LISTEN decides the one listener (loopback; Caddy publishes /signer/*).
ENV ASPNETCORE_HTTP_PORTS= \
    SIGNER_DATA_DIR=/data \
    SIGNER_LISTEN=http://127.0.0.1:18449
USER app
VOLUME ["/data"]
ENTRYPOINT ["/app/pifa21-signer"]
CMD ["serve"]
