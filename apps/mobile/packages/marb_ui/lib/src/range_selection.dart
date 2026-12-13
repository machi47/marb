import 'dart:async';
import 'dart:math' as math;
import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/scheduler.dart';
import 'package:flutter/services.dart';

/// Pure range state. Item IDs are supplied by the current authorized view.
/// A drag uses a snapshot of selection at its start, so reversing the drag
/// correctly deselects the portion traversed in the opposite direction.
class MarbRangeSelection extends ChangeNotifier{
  List<String> _ordered=const [];
  Map<String,int> _indices=const {};
  Set<String> _selected={};
  Set<String>? _base;
  int? _anchor,_last;
  bool _adding=true;
  Set<String> get selected=>Set.unmodifiable(_selected);
  bool get active=>_selected.isNotEmpty;
  bool get dragging=>_anchor!=null;
  int get count=>_selected.length;
  int get availableCount=>_ordered.length;
  bool contains(String id)=>_selected.contains(id);
  void replaceItems(Iterable<String> ids){
    final next=ids.toList(growable:false);
    if(next.toSet().length!=next.length)throw ArgumentError('Duplicate selection IDs');
    if(listEquals(next,_ordered))return;
    end();
    _ordered=next;_indices={for(var i=0;i<next.length;i++)next[i]:i};
    _commit(_selected.where(_indices.containsKey).toSet());
  }
  void _commit(Set<String> next){
    if(setEquals(next,_selected))return;
    _selected=next;notifyListeners();
  }
  void toggle(String id){
    if(!_indices.containsKey(id))return;
    end();final next=Set<String>.of(_selected);
    if(!next.add(id))next.remove(id);_commit(next);
  }
  void selectLoaded(){end();_commit(_ordered.toSet());}
  void clear(){end();_commit({});}
  bool begin(String id){
    final index=_indices[id];if(index==null)return false;
    end();_anchor=index;_base=Set.of(_selected);_adding=!_selected.contains(id);_last=null;
    extend(id);return true;
  }
  void extend(String id){
    final anchor=_anchor,index=_indices[id],base=_base;
    if(anchor==null||index==null||base==null||_last==index)return;
    _last=index;
    final next=Set<String>.of(base);
    for(var i=math.min(anchor,index);i<=math.max(anchor,index);i++){
      if(_adding){next.add(_ordered[i]);}else{next.remove(_ordered[i]);}
    }
    _commit(next);
  }
  void end(){_anchor=null;_last=null;_base=null;}
}

/// The long-press recognizer lives on the viewport, not on a recyclable
/// sliver cell. Dragging remains active when the anchor scrolls off screen.
class MarbSelectionViewport extends StatefulWidget{
  const MarbSelectionViewport({super.key,required this.selection,required this.scroll,
    required this.child,this.toolbar,this.enabled=true});
  final MarbRangeSelection selection;
  final ScrollController scroll;
  final Widget child;
  final Widget? toolbar;
  final bool enabled;
  @override State<MarbSelectionViewport> createState()=>_MarbSelectionViewportState();
}
class _MarbSelectionViewportState extends State<MarbSelectionViewport>{
  final _viewport=GlobalKey();
  final Map<String,BuildContext> _visible={};
  late final Ticker _ticker=Ticker(_tick);
  Offset? _pointer;
  Duration _elapsed=Duration.zero;
  bool _framePending=false;
  @override void didChangeDependencies(){
    super.didChangeDependencies();if(!TickerMode.of(context))_finish();
  }
  @override void didUpdateWidget(covariant MarbSelectionViewport old){
    super.didUpdateWidget(old);
    if(old.selection!=widget.selection||old.scroll!=widget.scroll||!widget.enabled){
      old.selection.end();_stop();
    }
  }
  Rect? _rect(BuildContext? context){
    if(context==null||!context.mounted)return null;
    final object=context.findRenderObject();
    if(object is! RenderBox||!object.attached||!object.hasSize)return null;
    return object.localToGlobal(Offset.zero)&object.size;
  }
  String? _hit(Offset p){
    final viewport=_rect(_viewport.currentContext);
    if(viewport==null||!viewport.contains(p))return null;
    String? closest;double distance=12.0;
    for(final e in _visible.entries){
      final rect=_rect(e.value);
      if(rect==null||!rect.overlaps(viewport))continue;
      final clipped=rect.intersect(viewport);
      if(clipped.contains(p))return e.key;
      final dx=math.max(clipped.left-p.dx,math.max(0.0,p.dx-clipped.right));
      final dy=math.max(clipped.top-p.dy,math.max(0.0,p.dy-clipped.bottom));
      final d=math.sqrt(dx*dx+dy*dy);
      if(d<distance){distance=d;closest=e.key;}
    }
    return closest;
  }
  void _start(LongPressStartDetails details){
    if(!widget.enabled)return;
    final id=_hit(details.globalPosition);
    if(id==null||!widget.selection.begin(id))return;
    _pointer=details.globalPosition;_elapsed=Duration.zero;
    unawaited(HapticFeedback.selectionClick().catchError((Object _){}));
    if(!_ticker.isActive)_ticker.start();
  }
  void _move(LongPressMoveUpdateDetails details){
    if(_pointer==null||!widget.selection.dragging)return;
    _pointer=details.globalPosition;_extend();
  }
  void _extend(){
    final p=_pointer;
    if(p==null||!widget.selection.dragging)return;
    final bounds=_rect(_viewport.currentContext);
    if(bounds==null||p.dx<bounds.left-8||p.dx>bounds.right+8)return;
    final inside=Offset(p.dx.clamp(bounds.left+1,bounds.right-1).toDouble(),
      p.dy.clamp(bounds.top+1,bounds.bottom-1).toDouble());
    final hit=_hit(inside);if(hit!=null)widget.selection.extend(hit);
  }
  /// Quadratic edge pressure, bounded in physical logical pixels per second.
  /// Slow near the edge-zone boundary; accelerate smoothly toward the edge.
  void _tick(Duration elapsed){
    final p=_pointer;
    if(p==null||!widget.selection.dragging||!widget.enabled){_stop();return;}
    final dt=((elapsed-_elapsed).inMicroseconds/1000000).clamp(0.0,.05).toDouble();
    _elapsed=elapsed;
    final bounds=_rect(_viewport.currentContext);
    if(dt<=0||bounds==null||!widget.scroll.hasClients||p.dx<bounds.left-8||p.dx>bounds.right+8)return;
    final edge=math.min(92.0,bounds.height*.24);
    if(edge<=0)return;
    final top=((bounds.top+edge-p.dy)/edge).clamp(0.0,1.0).toDouble();
    final bottom=((p.dy-(bounds.bottom-edge))/edge).clamp(0.0,1.0).toDouble();
    final speed=(bottom*bottom-top*top)*1500;
    final pos=widget.scroll.position;
    final target=(pos.pixels+speed*dt).clamp(pos.minScrollExtent,pos.maxScrollExtent).toDouble();
    if((target-pos.pixels).abs()>.1)widget.scroll.jumpTo(target);
    if(!_framePending){
      _framePending=true;
      WidgetsBinding.instance.addPostFrameCallback((_){
        _framePending=false;if(mounted)_extend();
      });
    }
  }
  void _stop(){_pointer=null;_elapsed=Duration.zero;if(_ticker.isActive)_ticker.stop();}
  void _finish(){widget.selection.end();_stop();}
  @override void dispose(){_finish();_ticker.dispose();_visible.clear();super.dispose();}
  @override Widget build(BuildContext context)=>_SelectionRegistration(
    add:(id,ctx)=>_visible[id]=ctx,
    remove:(id,ctx){if(identical(_visible[id],ctx))_visible.remove(id);},
    child:Stack(fit:StackFit.expand,children:[
      GestureDetector(key:_viewport,behavior:HitTestBehavior.translucent,
        onLongPressStart:widget.enabled?_start:null,onLongPressMoveUpdate:widget.enabled?_move:null,
        onLongPressEnd:widget.enabled?(_)=>_finish():null,onLongPressCancel:widget.enabled?_finish:null,
        child:widget.child),
      if(widget.toolbar!=null)ListenableBuilder(listenable:widget.selection,builder:(context,_)=>
        widget.selection.active?Align(alignment:Alignment.bottomCenter,child:widget.toolbar!):const SizedBox.shrink()),
    ]));
}
class _SelectionRegistration extends InheritedWidget{
  const _SelectionRegistration({required this.add,required this.remove,required super.child});
  final void Function(String,BuildContext) add,remove;
  @override bool updateShouldNotify(covariant _SelectionRegistration old)=>false;
}

/// Register only the mounted, laid-out tiles. Selection is independent of
/// tile recycling, and accessibility/tap use the same ID-based state.
class MarbSelectableTile extends StatefulWidget{
  const MarbSelectableTile({super.key,required this.id,required this.selection,required this.builder});
  final String id;
  final MarbRangeSelection selection;
  final Widget Function(BuildContext context,bool selected,bool selecting) builder;
  @override State<MarbSelectableTile> createState()=>_MarbSelectableTileState();
}
class _MarbSelectableTileState extends State<MarbSelectableTile>{
  _SelectionRegistration? _registration;
  @override void didChangeDependencies(){
    super.didChangeDependencies();
    _registration?.remove(widget.id,context);
    _registration=context.dependOnInheritedWidgetOfExactType<_SelectionRegistration>();
    _registration?.add(widget.id,context);
  }
  @override void didUpdateWidget(covariant MarbSelectableTile old){
    super.didUpdateWidget(old);
    if(old.id!=widget.id){_registration?.remove(old.id,context);_registration?.add(widget.id,context);}
  }
  @override void dispose(){_registration?.remove(widget.id,context);super.dispose();}
  @override Widget build(BuildContext context)=>ListenableBuilder(listenable:widget.selection,
    builder:(context,_)=>Semantics(selected:widget.selection.contains(widget.id),
      child:widget.builder(context,widget.selection.contains(widget.id),widget.selection.active)));
}
class MarbSelectionToolbar extends StatelessWidget{
  const MarbSelectionToolbar({super.key,required this.selection,this.actions=const []});
  final MarbRangeSelection selection;
  final List<Widget> actions;
  @override Widget build(BuildContext context){
    final c=Theme.of(context).colorScheme;
    return ListenableBuilder(listenable:selection,builder:(context,_)=>Material(
      color:c.surface,elevation:6,child:SafeArea(top:false,child:Padding(
        padding:const EdgeInsets.fromLTRB(12,6,12,8),
        child:Wrap(spacing:6,runSpacing:4,crossAxisAlignment:WrapCrossAlignment.center,children:[
          IconButton(tooltip:'Clear selection',onPressed:selection.clear,icon:const Icon(Icons.close)),
          Text('${selection.count} selected',style:Theme.of(context).textTheme.titleMedium),
          TextButton(onPressed:selection.count==selection.availableCount?null:selection.selectLoaded,
            child:const Text('Select loaded')),
          ...actions,
        ]),
      ))));
  }
}
