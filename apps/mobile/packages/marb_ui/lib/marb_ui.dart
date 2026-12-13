import 'package:flutter/material.dart';

/// Neutral surfaces with a single indigo action color. The original cat mark
/// retains its own colors; it is not the palette for every screen.
ThemeData marbTheme(Brightness brightness) {
  final dark = brightness == Brightness.dark;
  final scheme = ColorScheme.fromSeed(
    seedColor: const Color(0xff5559cf), brightness: brightness,
  ).copyWith(
    primary: dark ? const Color(0xffc0c3ff) : const Color(0xff474bc0),
    onPrimary: dark ? const Color(0xff181b52) : Colors.white,
    primaryContainer: dark ? const Color(0xff30346c) : const Color(0xffe6e7ff),
    onPrimaryContainer: dark ? const Color(0xffededff) : const Color(0xff272970),
    surface: dark ? const Color(0xff151519) : const Color(0xfff8f8fa),
    onSurface: dark ? const Color(0xfff1f0f4) : const Color(0xff202128),
    onSurfaceVariant: dark ? const Color(0xffc0bec8) : const Color(0xff5a5b67),
    surfaceContainerLowest: dark ? const Color(0xff111115) : Colors.white,
    surfaceContainerLow: dark ? const Color(0xff1c1c22) : Colors.white,
    surfaceContainer: dark ? const Color(0xff24242c) : const Color(0xffefeff3),
    surfaceContainerHigh: dark ? const Color(0xff2d2d36) : const Color(0xffe8e8ee),
    outline: dark ? const Color(0xff93909d) : const Color(0xff777785),
    outlineVariant: dark ? const Color(0xff41414c) : const Color(0xffdedee6),
    secondaryContainer: dark ? const Color(0xff34354b) : const Color(0xffe9e9f6),
    onSecondaryContainer: dark ? const Color(0xffe6e5fa) : const Color(0xff30314c),
  );
  final base = ThemeData(useMaterial3: true, colorScheme: scheme,
    scaffoldBackgroundColor: scheme.surface, visualDensity: VisualDensity.standard,
    materialTapTargetSize: MaterialTapTargetSize.padded);
  final text = base.textTheme;
  return base.copyWith(
    textTheme: text.copyWith(
      headlineLarge: text.headlineLarge!.copyWith(fontWeight: FontWeight.w700, letterSpacing: -0.8, height: 1.12),
      headlineMedium: text.headlineMedium!.copyWith(fontWeight: FontWeight.w700, letterSpacing: -0.5, height: 1.16),
      headlineSmall: text.headlineSmall!.copyWith(fontWeight: FontWeight.w700, height: 1.2),
      titleLarge: text.titleLarge!.copyWith(fontWeight: FontWeight.w600),
      titleMedium: text.titleMedium!.copyWith(fontWeight: FontWeight.w600),
      bodyLarge: text.bodyLarge!.copyWith(height: 1.42),
      bodyMedium: text.bodyMedium!.copyWith(height: 1.4),
    ),
    appBarTheme: AppBarTheme(backgroundColor: scheme.surface, foregroundColor: scheme.onSurface,
      elevation: 0, scrolledUnderElevation: 0, surfaceTintColor: Colors.transparent,
      titleTextStyle: text.titleLarge!.copyWith(fontWeight: FontWeight.w700, color: scheme.onSurface)),
    cardTheme: CardThemeData(color: scheme.surfaceContainerLow, margin: EdgeInsets.zero, elevation: 0,
      surfaceTintColor: Colors.transparent, shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(20),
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
    navigationBarTheme: NavigationBarThemeData(backgroundColor: scheme.surfaceContainerLow,
      indicatorColor: scheme.primaryContainer, elevation: 0),
    navigationRailTheme: NavigationRailThemeData(backgroundColor: scheme.surfaceContainerLow,
      indicatorColor: scheme.primaryContainer),
    dividerTheme: DividerThemeData(color: scheme.outlineVariant, space: 1),
    progressIndicatorTheme: ProgressIndicatorThemeData(color: scheme.primary, linearTrackColor: scheme.surfaceContainerHigh),
    chipTheme: base.chipTheme.copyWith(shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(14))),
  );
}

/// Exact geometry/colors of the original Marb cat SVG, rendered natively.
/// No cloud-logo substitution or raster dependency.
class MarbMark extends StatelessWidget {
  const MarbMark({super.key, this.size = 36});
  final double size;
  @override Widget build(BuildContext context) => ExcludeSemantics(
    child: SizedBox.square(dimension: size, child: CustomPaint(painter: _CatMark())));
}
class _CatMark extends CustomPainter {
  @override void paint(Canvas canvas, Size size) {
    canvas.save(); canvas.scale(size.width / 64, size.height / 64);
    final ink = Paint()..color = const Color(0xff173e38);
    final fur = Paint()..color = const Color(0xffb9e5c3);
    canvas.drawRRect(RRect.fromRectAndRadius(const Rect.fromLTWH(0, 0, 64, 64), const Radius.circular(19)), ink);
    final cat = Path()..moveTo(12,37)..lineTo(12,22)..lineTo(23,31)
      ..lineTo(32,18)..lineTo(41,31)..lineTo(52,22)..lineTo(52,37)
      ..cubicTo(52,47,43,54,32,54)..cubicTo(21,54,12,47,12,37)..close();
    canvas.drawPath(cat, fur);
    canvas.drawCircle(const Offset(24,38),2.5,ink);
    canvas.drawCircle(const Offset(40,38),2.5,ink);
    canvas.drawPath(Path()..moveTo(29,45)..lineTo(35,45)..lineTo(32,48)..close(),ink);
    canvas.restore();
  }
  @override bool shouldRepaint(covariant _CatMark oldDelegate) => false;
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
        Icon(error?Icons.info_outline:Icons.info_outline, color:ink, size:20),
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
