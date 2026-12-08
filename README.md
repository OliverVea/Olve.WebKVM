# Olve.WebKVM

<!-- What this service is and who it's for, in a sentence or two. -->

The design lives in [docs/design/](docs/design/); building it is in [CONTRIBUTING.md](CONTRIBUTING.md).

## Use

On the tailnet: [olve-webkvm-private.ovea.pro](https://olve-webkvm-private.ovea.pro) (prod)
and [olve-webkvm-beta.ovea.pro](https://olve-webkvm-beta.ovea.pro) (beta), once the routes
are registered in `Olve.Homelab`. Every push to `main` deploys beta, then prod, through the
Olve.Pipelines pipeline "Olve.WebKVM".

Started from the `olve-api` `dotnet new` template (OliverVea's API template on GitHub and NuGet).
