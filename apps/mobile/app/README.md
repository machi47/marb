# Native Marb app
Flutter 3.38.5 / Dart 3.10 per integration toolchain. Flutter upstream BSD-3-Clause: https://github.com/flutter/flutter/tree/3.38.5. Package dependencies are sibling marb_api and marb_ui; no added telemetry. Build from repository checkout:
```sh
cd apps/mobile/app
python3 tool/bootstrap_platforms.py
flutter pub get
flutter analyze
flutter test
flutter build apk --debug
```
Debug APK: build/app/outputs/flutter-apk/app-debug.apk. It is development/debug signed, not production signed. On macOS with Xcode and CocoaPods: flutter build ios --no-codesign; physical iOS requires provisioning and signing. Generated runner files are not yet committed because Flutter SDK is unavailable; bootstrap uses exact SDK and preserves tracked security overrides. Lane 12 must run bootstrap before Flutter CI; lockfile generation, generated files review, Android/iOS runtime and licensing gates remain.
Shell: Home/Photos/Drive/Media/Transfers/Settings, adaptive rail or scrollable navigation, system/light/dark, storage and jobs by personal/household scope, account/authorized read-only members, pairing preview/confirm/claim/compare/approval/one-shot redeem UI via ConnectionPort, server selection and confirmed sign-out/local removal, background clearing and resume revalidation. Peer module UI registered through explicit feature builders; no provider secrets. Main composition currently uses explicit unavailable port; lane 09 public generic pinned transport and secure vault adapter integration requested in issue #12. No actual enrollment, QR scanning, background transfer, share-sheet, offline cache, compression mutation, protection or host management claim. Do not pass bearer to CA-only API. No production signing or license decision.
