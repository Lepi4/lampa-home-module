# TMDB cache and monitoring

HomeMedia normalizes duplicate separators in TMDB image URLs. Install the
optional payload guard separately, as it patches the upstream Lampac
controller. Run `python3 deploy/tmdb-cache-guard.py --check` against the
controller before updating and keep a copy for rollback. The installer accepts
`--source` for layouts such as `/lampac/module/Proxy/TmdbProxy/Controller.cs`.
It applies only to the tested upstream revision. Restart Lampac after it
changes. To persist the guard in Docker, apply it while building the image.

Run `python3 deploy/tmdb-health-check.py --lampac-root /opt/lampac --publish`
every two minutes in the Lampac service's network namespace. Use `/lampac`
for the Docker image. The probe checks a local card and poster and verifies TLS
and the response from both upstream domains with the configured proxy. Lampac
reports a compact, time-limited result as `tmdb` on `/home/health`. Home
Assistant can consume it using `deploy/tmdb-health-ha.example.yaml` as a
package after substituting its local server address.
