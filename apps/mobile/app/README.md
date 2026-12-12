# Native Marb app
Flutter 3.38.5 / Dart 3.10 per integration toolchain. Flutter upstream BSD-3-Clause: https://github.com/flutter/flutter/tree/3.38.5. Package dependencies are sibling marb_api and marb_ui and lane 09's exact Git revision bbdc95bbda4dc2399f5727fbd17b19114ea0ffa8 (convert to sibling path after integration). Flutter secure storage 11.2.0 matches lane 09. No added telemetry. Build from repository checkout:
```sh
cd apps/mobile/app
python3 tool/compose_features.py  # after assembling peer lanes; review changes
python3 tool/bootstrap_platforms.py
flutter pub get
flutter analyze
flutter test
flutter build apk --debug
```
Debug APK: build/app/outputs/flutter-apk/app-debug.apk. It is development/debug signed, not production signed. On macOS with Xcode and CocoaPods: flutter build ios --no-codesign; physical iOS requires provisioning and signing. Generated runner files are not yet committed because Flutter SDK is unavailable; bootstrap uses exact SDK and preserves tracked security overrides. Lane 12 must run bootstrap before Flutter CI; lockfile generation, generated files review, Android/iOS runtime and licensing gates remain.
Shell: Home/Photos/Drive/Media/Transfers/Settings, adaptive rail or scrollable navigation, system/light/dark, storage and jobs by personal/household scope, account/authorized read-only members, pairing preview/confirm/claim/compare/approval/one-shot redeem UI via ConnectionPort, server selection and confirmed sign-out/local removal, background clearing and resume revalidation. Peer read-only photo and protection modules automatically register from reviewed local sibling packages when compose_features.py is run after assembly; absent packages remain unavailable. Features get a stable session context in a bounded viewport. Local dependency resolution must succeed without overrides. No provider secrets. Main composition uses lane 09's actual pinned transport, secure vault and QR/paste onboarding. It verifies the enrolled account and server before storing credentials; selection uses the pinned gateway. The public peer API currently exposes GET but not authenticated POST/refresh/logout (issue #12). Expired access sessions lock; removal is local only and users are told to revoke remotely. No end-to-end enrollment or QR camera runtime verification yet; no background transfer, share-sheet, offline cache, compression mutation, protection or host management claim. Do not pass bearer to CA-only API. No production signing or license decision.
