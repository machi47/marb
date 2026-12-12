import 'package:flutter/material.dart';

ThemeData marbTheme(Brightness brightness) {
  final colors=ColorScheme.fromSeed(seedColor:const Color(0xff17654c),brightness:brightness);
  return ThemeData(useMaterial3:true,colorScheme:colors,visualDensity:VisualDensity.standard,
    inputDecorationTheme:const InputDecorationTheme(border:OutlineInputBorder()),
    cardTheme:const CardThemeData(margin:EdgeInsets.zero));
}
class MarbPanel extends StatelessWidget {
  const MarbPanel({super.key,required this.title,required this.child});
  final String title;
  final Widget child;
  @override Widget build(BuildContext context)=>Card(child:Padding(padding:const EdgeInsets.all(16),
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
    return Semantics(liveRegion:true,child:Card(color:error?colors.errorContainer:colors.secondaryContainer,
      child:Padding(padding:const EdgeInsets.all(12),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
        Text(message,style:TextStyle(color:error?colors.onErrorContainer:colors.onSecondaryContainer)),
        if(retry!=null) TextButton(onPressed:retry,child:const Text('Retry')),
      ]))));
  }
}
String marbBytes(int bytes) {
  const units=['B','KiB','MiB','GiB','TiB','PiB'];
  double value=bytes.toDouble();int i=0;
  while(value>=1024&&i<units.length-1){value/=1024;i++;}
  return '${value.toStringAsFixed(i==0?0:1)} ${units[i]}';
}
