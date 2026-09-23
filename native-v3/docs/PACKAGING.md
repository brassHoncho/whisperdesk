# Development packaging and Store gates

`scripts/package-preview.ps1` builds an unsigned, x64 development MSIX into a
unique folder under `native-v3/artifacts/packages`, extracts that artifact, and
runs a read-only package-input audit. It does not install, sign, upload, or change
the legacy application. Run the regular build script afterward when returning
to unpackaged development, since MSIX changes the build properties.
Build/restore can contact configured NuGet feeds for development dependencies.
This is not inference traffic and includes no microphone audio or transcripts.
Build scripts restore their temporary .NET environment settings on return.
The script discovers the installed Visual Studio symbol tool through `vswhere`
when available. Both Debug and Release MSIX builds have been exercised; Release
completed without warnings and produced symbols. Unused transitive WebView2
assets are excluded in the project; the app does not instantiate browser controls.
The App explicitly includes `Notices/THIRD_PARTY_NOTICES_LICENSE_STORAGE.md` in build and publish output for every runtime profile. It contains the full notice for the pinned Windows protected-storage dependency. This app-level file is separate from the fixed speech-runtime staging manifest. The configuration tests and unpackaged build check do not prove final MSIX inclusion, complete dependency-license coverage, signing, or Store acceptance.

This base package intentionally contains no ASR/wake-word model weights or user
data. The current development preview uses locally selected runtime/model files;
production model acquisition and signed manifest infrastructure are separate
release requirements. A model-free package is not by itself a ready product.

The source manifest's development identity must be replaced with the actual
Partner Center identity before producing a Store submission. Do not invent a
publisher name or present an unsigned preview as installable from the Store.
No certificate is created or purchased by these scripts. The Store signing
route does not make an arbitrary unsigned MSIX ready for direct distribution.

The input audit rejects known model/data/secret/legacy/browser file patterns,
private-key markers, linked inputs, missing manifests, and unsupported package
architecture. It is a narrowly scoped engineering guard, not an exhaustive
secret detector, binary provenance audit, or Windows App Certification Kit.

Remaining production gates include complete third-party notices and binary
provenance, authenticated/signed model manifests, safe explicit legacy import,
real microphone and insertion acceptance, keyboard/accessibility/device stress,
clean-machine install/update/uninstall, Partner Center identity/capability and
privacy review, and actual Microsoft certification. These cannot be inferred
from compilation or a package-input audit.
