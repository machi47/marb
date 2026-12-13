import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_ui/marb_ui.dart';

void main() {
  test('Marb uses white paper and true OLED black with distinct semantic colors', () {
    final light = marbTheme(Brightness.light);
    final dark = marbTheme(Brightness.dark);
    expect(light.scaffoldBackgroundColor, Colors.white);
    expect(dark.scaffoldBackgroundColor, Colors.black);
    expect(light.colorScheme.surface, Colors.white);
    expect(dark.colorScheme.surface, Colors.black);
    expect(light.colorScheme.onSurface, isNot(Colors.white));
    expect(dark.colorScheme.onSurface, isNot(Colors.black));
    expect(light.textTheme.bodyMedium!.fontFamily, contains('Manrope'));
    expect(dark.textTheme.headlineLarge!.fontVariations, isNotEmpty);
  });
  testWidgets('licensed typography asset is bundled offline', (tester) async {
    final font = await rootBundle.load('packages/marb_ui/assets/fonts/Manrope-Variable.ttf');
    final license = await rootBundle.loadString('packages/marb_ui/assets/fonts/OFL.txt');
    expect(font.lengthInBytes, 164700);
    expect(license, contains('SIL OPEN FONT LICENSE'));
    await tester.pumpWidget(MaterialApp(theme: marbTheme(Brightness.light),
      home: const Scaffold(body: Center(child: MarbMark()))));
    expect(find.byType(MarbMark), findsOneWidget);
    expect(tester.takeException(), isNull);
  });
}
