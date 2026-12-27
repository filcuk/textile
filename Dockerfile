FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot AS build
WORKDIR /source
COPY . .
RUN dotnet publish src/Textile -c Release -p:PublishAot=true --use-current-runtime -o /out

# No shell or package manager, and a user without privileges. Schedules need the time zones of "extra".
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled-extra
LABEL org.opencontainers.image.source="https://github.com/filcuk/textile" \
      org.opencontainers.image.description="Local emulator of the Fabric and Power BI REST APIs" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /out ./
# The base image sets a port that textile does not use.
ENV ASPNETCORE_HTTP_PORTS=
EXPOSE 5080
# A container's loopback address cannot be published, so the port must be limited when running it.
ENTRYPOINT ["/app/textile", "serve", "--listen", "0.0.0.0"]
