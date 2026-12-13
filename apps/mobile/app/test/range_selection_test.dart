import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_ui/marb_ui.dart';

void main(){
  test('range selection reverses, retains earlier selection, and removes expired IDs',(){
    final s=MarbRangeSelection();addTearDown(s.dispose);
    s.replaceItems(['a','b','c','d','e','f']);
    s.toggle('f');expect(s.begin('b'),isTrue);s.extend('e');
    expect(s.selected,{'b','c','d','e','f'});
    s.extend('c');expect(s.selected,{'b','c','f'});
    s.end();s.begin('b');s.extend('c');s.end();
    expect(s.selected,{'f'});
    s.replaceItems(['a','b']);expect(s.active,isFalse);
    s.selectLoaded();expect(s.selected,{'a','b'});s.clear();expect(s.count,0);
  });
  testWidgets('long press and drag selects mounted rows and releases for normal scrolling',(tester)async{
    final s=MarbRangeSelection(),scroll=ScrollController();
    addTearDown(s.dispose);addTearDown(scroll.dispose);
    s.replaceItems(List.generate(30,(i)=>'$i'));
    await tester.pumpWidget(MaterialApp(home:Scaffold(body:MarbSelectionViewport(
      selection:s,scroll:scroll,child:ListView.builder(controller:scroll,itemExtent:54,itemCount:30,
        itemBuilder:(context,i)=>MarbSelectableTile(id:'$i',selection:s,builder:(context,selected,selecting)=>
          ListTile(key:ValueKey('row-$i'),title:Text('Row $i'),onTap:()=>s.toggle('$i')))),
    ))));
    final gesture=await tester.startGesture(tester.getCenter(find.byKey(const ValueKey('row-1'))));
    await tester.pump(const Duration(milliseconds:650));
    await gesture.moveTo(tester.getCenter(find.byKey(const ValueKey('row-5'))));
    await tester.pump();
    expect(s.selected,{'1','2','3','4','5'});
    await gesture.up();await tester.pumpAndSettle();
    expect(s.dragging,isFalse);
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
