import 'dart:io';
import 'dart:ui' as ui;
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_app/main.dart';

/// Screens are produced by the actual Flutter tree; these are test evidence
/// of the disconnected app, not promotional artwork or production user data.
void main(){
  TestWidgetsFlutterBinding.ensureInitialized();
  final output=Platform.environment['MARB_RENDER_OUTPUT'];
  for(final brightness in [Brightness.light,Brightness.dark]){
    for(final viewport in [(390.0,844.0,'phone'),(760.0,860.0,'unfolded')]){
      testWidgets('render ${brightness.name} ${viewport.$3}',(tester)async{
        tester.view.physicalSize=Size(viewport.$1,viewport.$2);
        tester.view.devicePixelRatio=1;
        tester.platformDispatcher.platformBrightnessTestValue=brightness;
        addTearDown(tester.view.resetPhysicalSize);
        addTearDown(tester.view.resetDevicePixelRatio);
        addTearDown(tester.platformDispatcher.clearPlatformBrightnessTestValue);
        // Load the exact bundled Manrope rather than widget-test Ahem.
        await tester.runAsync(()async{
          await (FontLoader('packages/marb_ui/Manrope')
            ..addFont(rootBundle.load('packages/marb_ui/assets/fonts/Manrope-Variable.ttf'))).load();
          await (FontLoader('MaterialIcons')
            ..addFont(rootBundle.load('fonts/MaterialIcons-Regular.otf'))).load();
        });
        final key=GlobalKey();
        await tester.pumpWidget(RepaintBoundary(key:key,child:const MarbApp()));
        await tester.pumpAndSettle();
        expect(find.text('Your digital life, at home.'),findsOneWidget);
        expect(tester.takeException(),isNull);
        Future<void> save(String name)async{
          if(output==null)return;
          final boundary=key.currentContext!.findRenderObject()! as RenderRepaintBoundary;
          await tester.runAsync(()async{
            final image=await boundary.toImage(pixelRatio:2);
            try{
              final bytes=await image.toByteData(format:ui.ImageByteFormat.png);
              if(bytes==null)throw StateError('Screenshot encoding failed');
              final file=File('$output/${viewport.$3}-${brightness.name}-$name.png');
              await file.parent.create(recursive:true);
              await file.writeAsBytes(bytes.buffer.asUint8List(bytes.offsetInBytes,bytes.lengthInBytes),flush:true);
            }finally{image.dispose();}
          });
        }
        await save('home');
        if(viewport.$3=='phone'){
          for(final screen in [(1,'photos'),(2,'drive'),(3,'media'),(4,'activity')]){
            await tester.tap(find.byKey(ValueKey('nav-${screen.$1}')));
            await tester.pumpAndSettle();
            expect(tester.takeException(),isNull);
            await save(screen.$2);
          }
        }
        await tester.pumpWidget(const SizedBox.shrink());
      });
    }
  }
}
