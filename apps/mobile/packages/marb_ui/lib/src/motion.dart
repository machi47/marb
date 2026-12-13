import 'dart:async';
import 'dart:math' as math;
import 'package:flutter/material.dart';
import 'package:marb_ui/marb_ui.dart' show MarbMark;

/// The app never waits for this animation. A completed request replaces it
/// immediately; reduced-motion users get the same information without motion.
class MarbLoading extends StatefulWidget {
  const MarbLoading({super.key, required this.label, this.size=58});
  final String label;
  final double size;
  @override State<MarbLoading> createState()=>_MarbLoadingState();
}
class _MarbLoadingState extends State<MarbLoading> with SingleTickerProviderStateMixin {
  late final AnimationController _phase=AnimationController(vsync:this,duration:const Duration(milliseconds:1350));
  Timer? _delay;
  bool _animate=false;
  @override void didChangeDependencies(){
    super.didChangeDependencies();
    final animate=!MediaQuery.disableAnimationsOf(context)&&TickerMode.of(context);
    if(animate==_animate)return;
    _animate=animate;_delay?.cancel();_phase.stop();
    if(animate){
      _delay=Timer(const Duration(milliseconds:140),(){
        if(mounted&&_animate)_phase.repeat();
      });
    }else{_phase.value=0;}
  }
  @override void dispose(){_delay?.cancel();_phase.dispose();super.dispose();}
  @override Widget build(BuildContext context){
    final color=Theme.of(context).colorScheme.onSurface;
    return Semantics(liveRegion:true,label:widget.label,child:ExcludeSemantics(child:Column(
      mainAxisSize:MainAxisSize.min,children:[
        RepaintBoundary(child:SizedBox.square(dimension:widget.size+18,
          child:CustomPaint(painter:_Orbit(_phase,color),
            child:Center(child:MarbMark(size:widget.size))))),
        const SizedBox(height:12),Text(widget.label,textAlign:TextAlign.center,
          style:Theme.of(context).textTheme.bodyMedium),
      ])));
  }
}
class _Orbit extends CustomPainter{
  _Orbit(this.phase,this.color):super(repaint:phase);
  final Animation<double> phase;
  final Color color;
  @override void paint(Canvas canvas,Size size){
    final center=size.center(Offset.zero);
    final radius=math.min(size.width,size.height)/2-2;
    final bounds=Rect.fromCircle(center:center,radius:radius);
    canvas.drawCircle(center,radius,Paint()..style=PaintingStyle.stroke
      ..strokeWidth=1.5..color=color.withValues(alpha:.09));
    final angle=phase.value*math.pi*2-math.pi/2;
    canvas.drawArc(bounds,angle,math.pi*.63,false,Paint()..style=PaintingStyle.stroke
      ..strokeCap=StrokeCap.round..strokeWidth=2..color=color.withValues(alpha:.76));
  }
  @override bool shouldRepaint(covariant _Orbit old)=>old.color!=color||old.phase!=phase;
}

/// Single low-contrast animation for an entire initial skeleton, rather than
/// a spinner/ticker per thumbnail. No sample file names or personal content.
class MarbSkeleton extends StatefulWidget{
  const MarbSkeleton({super.key,this.grid=false,this.count=6,this.label='Loading content'});
  final bool grid;
  final int count;
  final String label;
  @override State<MarbSkeleton> createState()=>_MarbSkeletonState();
}
class _MarbSkeletonState extends State<MarbSkeleton> with SingleTickerProviderStateMixin{
  late final AnimationController _phase=AnimationController(vsync:this,duration:const Duration(milliseconds:1500));
  bool _animate=false;
  @override void didChangeDependencies(){
    super.didChangeDependencies();
    final enabled=!MediaQuery.disableAnimationsOf(context)&&TickerMode.of(context);
    if(enabled==_animate)return;
    _animate=enabled;
    if(enabled){_phase.repeat(reverse:true);}else{_phase.stop();_phase.value=0;}
  }
  @override void dispose(){_phase.dispose();super.dispose();}
  @override Widget build(BuildContext context){
    final c=Theme.of(context).colorScheme;
    return Semantics(label:widget.label,child:ExcludeSemantics(child:RepaintBoundary(
      child:AnimatedBuilder(animation:_phase,builder:(context,_){
        final color=Color.lerp(c.surfaceContainer,c.surfaceContainerHigh,.2+_phase.value*.6)!;
        Widget bar(double h,double w)=>Container(height:h,width:w,
          decoration:BoxDecoration(color:color,borderRadius:BorderRadius.circular(10)));
        final count=widget.count.clamp(1,12).toInt();
        if(widget.grid)return LayoutBuilder(builder:(context,limits){
          final columns=(limits.maxWidth/126).floor().clamp(2,6).toInt();
          final width=(limits.maxWidth-(columns-1)*4)/columns;
          return Wrap(spacing:4,runSpacing:4,children:[for(var i=0;i<count;i++)bar(width,width)]);
        });
        return Column(children:[for(var i=0;i<count;i++)Padding(
          padding:const EdgeInsets.symmetric(vertical:9),child:Row(children:[
            bar(46,46),const SizedBox(width:14),Expanded(child:Column(
              crossAxisAlignment:CrossAxisAlignment.start,children:[
                FractionallySizedBox(widthFactor:.78,child:bar(13,double.infinity)),
                const SizedBox(height:8),FractionallySizedBox(widthFactor:.42,child:bar(10,double.infinity)),
              ])),
          ])))]);
      }),
    )));
  }
}
