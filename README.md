# Olve.WebKVM

<!-- What this service is and who it's for, in a sentence or two. -->

The design lives in [docs/design/](docs/design/); building it is in [CONTRIBUTING.md](CONTRIBUTING.md).

## Use

On the tailnet: [kvm-private.ovea.pro](https://kvm-private.ovea.pro) (prod)
and [kvm-beta.ovea.pro](https://kvm-beta.ovea.pro) (beta), routed by `Olve.Homelab`. The XIAOs
reach the device link on the LAN at `kvm-link.ovea.pro` (prod) and `kvm-link-beta.ovea.pro` (beta). Every push to `main` deploys beta, then prod, through the
Olve.Pipelines pipeline "Olve.WebKVM".

Started from the `olve-api` `dotnet new` template (OliverVea's API template on GitHub and NuGet).
