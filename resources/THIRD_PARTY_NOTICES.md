# Third-Party Notices

This file lists the third-party software distributed with the Windows installer
and the application runtime. It is bundled into the installer artifacts so that
distribution obligations are met without requiring a separate download.

The product name and application identifiers are defined in
`brand.config.json` and `docs/BRANDING.md`. Murge itself is licensed under
GPL-3.0-only; the complete application license is installed as `LICENSE.txt`.
Source-access instructions are installed as `SOURCE_CODE.md`.
This notice covers *third-party* components only and does not replace their
individual license texts.

## Application and runtime

The Windows client uses WinUI 3 and ships self-contained .NET and Windows
App SDK runtime files. See the runtime notices shipped with the application,
`licenses/windows-app-sdk.txt` and `licenses/windows-app-sdk-notice.txt`.
The Lucide icon masks are distributed with `Assets/Icons/Lucide-LICENSE.txt`.
Rust libraries are linked into desktop_core.dll. The crate versions, licenses
and upstream texts are listed in `licenses/rust-crates.txt`, generated from
`desktop-core/Cargo.lock`.

## Privileged Windows service

The Phase 9B Windows service statically links the following Go modules. Their
retained notices are installed with the application:

| Package | License file in the artifact | Version | License |
| --- | --- | --- | --- |
| github.com/Microsoft/go-winio | `licenses/go-winio.txt` | 0.6.2 | MIT |
| golang.org/x/sys | `licenses/go-x-sys.txt` | 0.47.0 | BSD-3-Clause |
| gopkg.in/yaml.v3 | `licenses/go-yaml-v3.txt` | 3.0.1 | MIT / Apache-2.0 |

## mihomo (proxy core)

The Windows installers include the official, unmodified mihomo stable archive
resolved at build time for the installer's architecture. Murge verifies the resolved archive SHA-256
again before extracting or executing it, and execution remains an explicit user
action. mihomo is licensed under GPL-3.0; the corresponding source for the exact
distributed version is linked in the bundled `SOURCE_CODE.md`; its version and
archive hashes are recorded in `mihomo-resolved.json`. The complete GPLv3 text is
installed as `LICENSE.txt`.

## Geodata databases

The installers also ship the `geosite.dat` (domain-list database),
`geoip.metadb` (IP-to-country metadata database), and `ASN.mmdb`
(autonomous-system metadata, published upstream as `GeoLite2-ASN.mmdb`) files built by the
MetaCubeX/meta-rules-dat project, distributed as unmodified release assets
(resolved from `latest` at build time and verified against the GitHub release
asset SHA-256 and size; recorded in bundled `geodata/resolved-assets.json`). The kernel requires these
databases to evaluate `GEOSITE`/`GEOIP` rules. The underlying data is assembled
by MetaCubeX from the v2fly domain-list-community and geoip projects; consult
<https://github.com/MetaCubeX/meta-rules-dat> for the data sources and their
respective license terms.

## Sub-Store logo

The Sub-Store navigation icon is adapted from the official Sub-Store-Front-End
favicon at <https://github.com/sub-store-org/Sub-Store-Front-End/blob/master/public/favicon.svg>.
Sub-Store-Front-End is licensed under GPL-3.0; Murge is distributed under the
same GPL-3.0-only license and retains the source attribution here.
