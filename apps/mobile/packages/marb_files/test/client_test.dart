import 'package:flutter_test/flutter_test.dart';
import 'package:marb_files/marb_files.dart';
void main(){
  final raw={'id':'12345678-1234-1234-1234-123456789012','locator':'opaque','name':'sample.bin','directory':false,'sizeBytes':2,'etag':'"a"','modifiedAt':null};
  test('valid page and encoded query',(){
    final page=MarbFilePage.fromJson({'items':[raw],'nextCursor':'next'});
    expect(page.items.single.sizeBytes,2);
    expect(Uri.parse(filesPath(folder:'x+&',query:'a/b',cursor:'abc')).queryParameters['folder'],'x+&');
  });
  test('reject duplicate IDs and unsafe names',(){
    expect(()=>MarbFilePage.fromJson({'items':[raw,raw]}),throwsFormatException);
    expect(()=>MarbFileEntry.fromJson({...raw,'name':'../bad'}),throwsFormatException);
    expect(()=>MarbFileEntry.fromJson({...raw,'sizeBytes':-1}),throwsFormatException);
  });
}
