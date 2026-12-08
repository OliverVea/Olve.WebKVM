// The API contract: one file per area. Every operation needs a bearer token unless the service
// marks its route anonymous (ApiConfiguration.MapApi).
import "@typespec/http";
import "./errors.tsp";
import "./instance.tsp";
import "./switches.tsp";
import "./switch-requests.tsp";
import "./device-setups.tsp";
import "./machines.tsp";
import "./profiles.tsp";
import "./switch-logs.tsp";
import "./events.tsp";

using Http;

@service(#{ title: "Olve.WebKVM" })
@useAuth(BearerAuth)
namespace Service;
