# Consumer design decision — Marb, not a provider dashboard

The initial screenshots exposed infrastructure capabilities before the user had an account, a server, or anything to browse. A color or font substitution cannot solve that hierarchy.

The public UI should answer three questions in order: what belongs here, how do I connect, what can I do now? After authentication, show the user's actual content, not provider services. Server operations live in Settings and Activity.

Design language:
- Paper white and OLED black; the original cat mark is the identity, not an app-wide green theme. Manrope is licensed and bundled. Category accents remain local to illustrations/icons, never status-only or whole-screen color.
- A single editorial welcome composition, with custom line art joining photos, files and media to the original Marb mark. No stock scenery, fake household data, or implication that an unpaired server is connected. Wide devices place the artwork beside the text; small screens and large system text stack naturally.
- One primary connection action and one explicit computer-setup action. Disconnected feature screens explain what each library is for, with actions rather than warning panels. Use progressive disclosure for technical states.
- Connected Photos/Drive/Media use content-centric layouts from the coordinated feature proposals; retain only same-session views. Gesture selection and caching are session-bound. Never hide a failed transfer behind an animation.
- Responsive touch targets, wrapping action text, accessible appearance controls, fixed five-destination navigation. Preserve the user's text scale and reduced-motion preference.
- Qualification uses actual Flutter-rendered PNGs at 390x844 and 760x860, light/dark, with all disconnected phone destinations. These are QA captures, not mockups. Review rendered output before calling the visual work complete. A later connected-device gate must validate real libraries, gesture behavior, animation jank and full server operation.

This checkpoint deliberately does not claim Google Photos/Drive parity, full offline behavior, native HDR, media artwork, or a released installer. It targets a cohesive first-run experience and prevents the repeat of the compact settings overflow.
