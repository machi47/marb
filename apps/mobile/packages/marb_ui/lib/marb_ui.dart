import 'dart:ui' show FontVariation;
import 'package:flutter/material.dart';
export 'src/motion.dart';
export 'src/range_selection.dart';

/// Paper-white and OLED-black surfaces, with a single monochrome brand.
ThemeData marbTheme(Brightness brightness) {
  final dark = brightness == Brightness.dark;
  final scheme = ColorScheme.fromSeed(
    seedColor: const Color(0xff68686f), brightness: brightness,
  ).copyWith(
    primary: dark ? const Color(0xfffafafa) : const Color(0xff161616),
    onPrimary: dark ? Colors.black : Colors.white,
    primaryContainer: dark ? const Color(0xff262626) : const Color(0xffededed),
    onPrimaryContainer: dark ? Colors.white : const Color(0xff161616),
    secondary: dark ? const Color(0xffcccccc) : const Color(0xff515151),
    onSecondary: dark ? Colors.black : Colors.white,
    surface: dark ? Colors.black : Colors.white,
    onSurface: dark ? const Color(0xfff5f5f5) : const Color(0xff161616),
    onSurfaceVariant: dark ? const Color(0xffb5b5b5) : const Color(0xff5c5c5c),
    surfaceContainerLowest: dark ? Colors.black : Colors.white,
    surfaceContainerLow: dark ? Colors.black : Colors.white,
    surfaceContainer: dark ? const Color(0xff141414) : const Color(0xfff5f5f5),
    surfaceContainerHigh: dark ? const Color(0xff202020) : const Color(0xffededed),
    surfaceContainerHighest: dark ? const Color(0xff292929) : const Color(0xffe4e4e4),
    outline: dark ? const Color(0xff828282) : const Color(0xff757575),
    outlineVariant: dark ? const Color(0xff303030) : const Color(0xffe5e5e5),
    secondaryContainer: dark ? const Color(0xff1c1c1c) : const Color(0xfff0f0f0),
    onSecondaryContainer: dark ? const Color(0xffefefef) : const Color(0xff292929),
    tertiary: dark ? const Color(0xffcccccc) : const Color(0xff515151),
    onTertiary: dark ? Colors.black : Colors.white,
    tertiaryContainer: dark ? const Color(0xff242424) : const Color(0xffeeeeee),
    onTertiaryContainer: dark ? Colors.white : const Color(0xff242424),
    surfaceTint: Colors.transparent,
  );
  final base = ThemeData(useMaterial3: true, colorScheme: scheme,
    fontFamily: 'packages/marb_ui/Manrope',
    scaffoldBackgroundColor: scheme.surface, visualDensity: VisualDensity.standard,
    materialTapTargetSize: MaterialTapTargetSize.padded);
  final text = base.textTheme;
  // The bundled variable font has a 200–800 weight axis. Specify the axis on
  // the major semantic styles rather than relying on synthetic bold.
  TextStyle weighted(TextStyle style, double weight) => style.copyWith(
    fontVariations: [FontVariation('wght', weight)],
  );
  return base.copyWith(
    textTheme: text.copyWith(
      headlineLarge: weighted(text.headlineLarge!.copyWith(fontWeight: FontWeight.w700, letterSpacing: -1.2, height: 1.12), 730),
      headlineMedium: weighted(text.headlineMedium!.copyWith(fontWeight: FontWeight.w700, letterSpacing: -0.8, height: 1.16), 710),
      headlineSmall: weighted(text.headlineSmall!.copyWith(fontWeight: FontWeight.w700, letterSpacing: -0.4, height: 1.2), 680),
      titleLarge: weighted(text.titleLarge!.copyWith(fontWeight: FontWeight.w600), 650),
      titleMedium: weighted(text.titleMedium!.copyWith(fontWeight: FontWeight.w600), 620),
      bodyLarge: weighted(text.bodyLarge!.copyWith(height: 1.46), 430),
      bodyMedium: weighted(text.bodyMedium!.copyWith(height: 1.44), 430),
      bodySmall: weighted(text.bodySmall!.copyWith(height: 1.35,fontWeight:FontWeight.w400), 440),
      titleSmall: weighted(text.titleSmall!.copyWith(fontWeight:FontWeight.w600), 620),
      labelLarge: weighted(text.labelLarge!.copyWith(fontWeight:FontWeight.w600), 620),
      labelMedium: weighted(text.labelMedium!.copyWith(fontWeight:FontWeight.w500), 520),
      labelSmall: weighted(text.labelSmall!.copyWith(fontWeight:FontWeight.w600), 580),
    ),
    appBarTheme: AppBarTheme(backgroundColor: scheme.surface, foregroundColor: scheme.onSurface,
      elevation: 0, scrolledUnderElevation: 0, surfaceTintColor: Colors.transparent,
      titleTextStyle: weighted(text.titleLarge!.copyWith(fontWeight: FontWeight.w700, color: scheme.onSurface), 700)),
    cardTheme: CardThemeData(color: scheme.surfaceContainerLow, margin: EdgeInsets.zero, elevation: 0,
      surfaceTintColor: Colors.transparent, shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(18),
        side: BorderSide(color: scheme.outlineVariant))),
    inputDecorationTheme: InputDecorationTheme(filled: true, fillColor: scheme.surfaceContainer,
      border: OutlineInputBorder(borderRadius: BorderRadius.circular(16), borderSide: BorderSide.none),
      enabledBorder: OutlineInputBorder(borderRadius: BorderRadius.circular(16), borderSide: BorderSide(color: scheme.outlineVariant)),
      focusedBorder: OutlineInputBorder(borderRadius: BorderRadius.circular(16), borderSide: BorderSide(color: scheme.primary, width: 2)),
      contentPadding: const EdgeInsets.symmetric(horizontal: 16, vertical: 15)),
    filledButtonTheme: FilledButtonThemeData(style: FilledButton.styleFrom(
      minimumSize: const Size(48, 52), padding: const EdgeInsets.symmetric(horizontal: 20, vertical: 14),
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(16)))),
    outlinedButtonTheme: OutlinedButtonThemeData(style: OutlinedButton.styleFrom(
      minimumSize: const Size(48, 52), padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 14),
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(16)))),
    textButtonTheme: TextButtonThemeData(style: TextButton.styleFrom(minimumSize: const Size(48,48))),
    navigationBarTheme: NavigationBarThemeData(backgroundColor: scheme.surface,
      indicatorColor: scheme.primaryContainer, elevation: 0, surfaceTintColor: Colors.transparent,
      height: 72, indicatorShape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(14)),
      labelTextStyle: WidgetStateProperty.resolveWith((states)=>TextStyle(
        fontSize: 11, fontWeight: states.contains(WidgetState.selected)?FontWeight.w700:FontWeight.w500,
        color: states.contains(WidgetState.selected)?scheme.onSurface:scheme.onSurfaceVariant,
        fontVariations:[FontVariation('wght',states.contains(WidgetState.selected)?700:540)]))),
    navigationRailTheme: NavigationRailThemeData(backgroundColor: scheme.surfaceContainerLow,
      indicatorColor: scheme.primaryContainer),
    dividerTheme: DividerThemeData(color: scheme.outlineVariant, space: 1),
    progressIndicatorTheme: ProgressIndicatorThemeData(color: scheme.primary, linearTrackColor: scheme.surfaceContainerHigh),
    chipTheme: base.chipTheme.copyWith(shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(14))),
  );
}

/// The original cat silhouette, now in monochrome. The in-app mark
/// reverses in dark mode, remaining visible even against an OLED-black page.
class MarbMark extends StatelessWidget {
  const MarbMark({super.key, this.size = 36});
  final double size;
  @override Widget build(BuildContext context) => ExcludeSemantics(
    child: SizedBox.square(dimension:size,child:CustomPaint(
      painter:_CatMark(Theme.of(context).brightness))));
}
/// Shared geometry for the wordmark, illustrations and loading animation.
void paintMarbMark(Canvas canvas,Rect rect,Brightness brightness){
  final dark=brightness==Brightness.dark;
  final base=dark?Colors.white:const Color(0xff161616);
  final catColor=dark?const Color(0xff161616):Colors.white;
  final ink=Paint()..color=base;
  final fur=Paint()..color=catColor;
  canvas.save();canvas.translate(rect.left,rect.top);canvas.scale(rect.width/64,rect.height/64);
  canvas.drawRRect(RRect.fromRectAndRadius(const Rect.fromLTWH(0,0,64,64),const Radius.circular(19)),ink);
  final cat=Path()..moveTo(12,37)..lineTo(12,22)..lineTo(23,31)
    ..lineTo(32,18)..lineTo(41,31)..lineTo(52,22)..lineTo(52,37)
    ..cubicTo(52,47,43,54,32,54)..cubicTo(21,54,12,47,12,37)..close();
  canvas.drawPath(cat,fur);
  canvas.drawCircle(const Offset(24,38),2.5,ink);
  canvas.drawCircle(const Offset(40,38),2.5,ink);
  canvas.drawPath(Path()..moveTo(29,45)..lineTo(35,45)..lineTo(32,48)..close(),ink);
  canvas.restore();
}
class _CatMark extends CustomPainter {
  const _CatMark(this.brightness);
  final Brightness brightness;
  @override void paint(Canvas canvas,Size size)=>paintMarbMark(canvas,Offset.zero&size,brightness);
  @override bool shouldRepaint(covariant _CatMark oldDelegate)=>brightness!=oldDelegate.brightness;
}

class MarbPanel extends StatelessWidget {
  const MarbPanel({super.key,required this.title,required this.child});
  final String title;
  final Widget child;
  @override Widget build(BuildContext context)=>Card(child:Padding(padding:const EdgeInsets.all(20),
    child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      Semantics(header:true,child:Text(title,style:Theme.of(context).textTheme.titleLarge)),
      const SizedBox(height:12),child,
    ])));
}
class MarbNotice extends StatelessWidget {
  const MarbNotice(this.message,{super.key,this.retry,this.error=false});
  final String message;
  final VoidCallback? retry;
  final bool error;
  @override Widget build(BuildContext context){
    final colors=Theme.of(context).colorScheme;
    final ink=error?colors.onErrorContainer:colors.onSecondaryContainer;
    return Semantics(liveRegion:true,child:Card(color:error?colors.errorContainer:colors.secondaryContainer,
      child:Padding(padding:const EdgeInsets.all(14),child:Row(crossAxisAlignment:CrossAxisAlignment.start,children:[
        Icon(error?Icons.error_outline:Icons.info_outline, color:ink, size:20),
        const SizedBox(width:10),
        Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(message,style:TextStyle(color:ink)),
          if(retry!=null) TextButton(onPressed:retry,child:const Text('Try again')),
        ])),
      ]))));
  }
}
String marbBytes(int bytes) {
  const units=['B','KiB','MiB','GiB','TiB','PiB'];
  double value=bytes.toDouble();int i=0;
  while(value>=1024&&i<units.length-1){value/=1024;i++;}
  return '${value.toStringAsFixed(i==0?0:1)} ${units[i]}';
}
