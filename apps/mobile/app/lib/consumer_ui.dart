import 'dart:math' as math;
import 'package:flutter/material.dart';
import 'package:marb_ui/marb_ui.dart';

enum MarbSpace { home, photos, drive, media, transfers }

extension MarbSpaceCopy on MarbSpace {
  String get title => switch(this) {
    MarbSpace.home => 'Home', MarbSpace.photos => 'Photos',
    MarbSpace.drive => 'Drive', MarbSpace.media => 'Media',
    MarbSpace.transfers => 'Activity',
  };
  IconData get icon => switch(this) {
    MarbSpace.home => Icons.home_outlined, MarbSpace.photos => Icons.photo_library_outlined,
    MarbSpace.drive => Icons.folder_outlined, MarbSpace.media => Icons.play_circle_outline,
    MarbSpace.transfers => Icons.swap_vert_rounded,
  };
  String get headline => switch(this) {
    MarbSpace.home => 'Your digital life, at home.',
    MarbSpace.photos => 'All your memories, together.',
    MarbSpace.drive => 'A place for everything.',
    MarbSpace.media => 'Make it a movie night.',
    MarbSpace.transfers => 'Keep track of your transfers.',
  };
  String get description => switch(this) {
    MarbSpace.home => 'Keep your photos, important files and favorite entertainment on a computer you own.',
    MarbSpace.photos => 'Find the photos and videos you care about, and choose what to back up from your phone.',
    MarbSpace.drive => 'Organize your documents in folders and keep the files you need close at hand.',
    MarbSpace.media => 'Your own collection of movies, shows and music, ready to enjoy when your library is connected.',
    MarbSpace.transfers => 'See uploads, downloads and work your home computer is doing for you.',
  };
  String get detail => switch(this) {
    MarbSpace.home => 'One app for your personal cloud.',
    MarbSpace.photos => 'Your memories and camera backup',
    MarbSpace.drive => 'Your files and folders',
    MarbSpace.media => 'Your movies, shows and music',
    MarbSpace.transfers => 'Uploads and downloads',
  };
}

/// Marb's library glyphs: one visual grid, consistent rounded strokes,
/// no rainbow palette or upstream logo. Artwork and navigation share them.
class MarbSpaceIcon extends StatelessWidget {
  const MarbSpaceIcon(this.space,{super.key,this.size=24,this.selected=false,this.color});
  final MarbSpace space;
  final double size;
  final bool selected;
  final Color? color;
  @override Widget build(BuildContext context)=>ExcludeSemantics(child:SizedBox.square(
    dimension:size,child:CustomPaint(painter:_SpaceGlyphPainter(space,
      color??IconTheme.of(context).color??Theme.of(context).colorScheme.onSurface,selected))));
}
class _SpaceGlyphPainter extends CustomPainter {
  const _SpaceGlyphPainter(this.space,this.color,this.selected);
  final MarbSpace space;
  final Color color;
  final bool selected;
  @override void paint(Canvas canvas,Size size){
    canvas.save();canvas.scale(size.width/24,size.height/24);
    _paintGlyph(canvas,space,color,selected?2.05:1.65);canvas.restore();
  }
  @override bool shouldRepaint(covariant _SpaceGlyphPainter oldDelegate)=>
    oldDelegate.space!=space||oldDelegate.color!=color||oldDelegate.selected!=selected;
}
void _paintGlyph(Canvas c,MarbSpace space,Color color,double weight){
  final p=Paint()..color=color..style=PaintingStyle.stroke..strokeWidth=weight
    ..strokeCap=StrokeCap.round..strokeJoin=StrokeJoin.round;
  void rect(double x,double y,double w,double h,double r)=>c.drawRRect(
    RRect.fromRectAndRadius(Rect.fromLTWH(x,y,w,h),Radius.circular(r)),p);
  switch(space){
    case MarbSpace.home:
      c.drawPath(Path()..moveTo(3,10)..lineTo(12,3)..lineTo(21,10)
        ..moveTo(5,9)..lineTo(5,20)..lineTo(10,20)..lineTo(10,14)
        ..lineTo(14,14)..lineTo(14,20)..lineTo(19,20)..lineTo(19,9),p);
      break;
    case MarbSpace.photos:
      c.drawPath(Path()..moveTo(5,17)..lineTo(3,17)..lineTo(3,4)
        ..quadraticBezierTo(3,3,4,3)..lineTo(17,3),p);
      rect(6,6,15,15,2.5);
      c.drawCircle(const Offset(16.7,10.2),1.35,p);
      c.drawPath(Path()..moveTo(7,18)..lineTo(11.6,13)..lineTo(15,16.5)
        ..lineTo(17.4,14.3)..lineTo(20,17),p);
      break;
    case MarbSpace.drive:
      c.drawPath(Path()..moveTo(3,7)..quadraticBezierTo(3,5,5,5)
        ..lineTo(10,5)..lineTo(12.5,8)..lineTo(19,8)..quadraticBezierTo(21,8,21,10)
        ..lineTo(21,18)..quadraticBezierTo(21,20,19,20)..lineTo(5,20)
        ..quadraticBezierTo(3,20,3,18)..close(),p);
      c.drawLine(const Offset(3,10.5),const Offset(21,10.5),p);
      break;
    case MarbSpace.media:
      rect(3,4.5,18,15,3.2);
      c.drawPath(Path()..moveTo(10,8.3)..lineTo(15.7,12)..lineTo(10,15.7)..close(),p);
      break;
    case MarbSpace.transfers:
      c.drawPath(Path()..moveTo(7,20)..lineTo(7,4)..moveTo(3,8)
        ..lineTo(7,4)..lineTo(11,8)..moveTo(17,4)..lineTo(17,20)
        ..moveTo(13,16)..lineTo(17,20)..lineTo(21,16),p);
      break;
  }
}

/// Small editorial diagrams of actual product concepts. Each composition
/// has the same material, stroke and scale. No stock pictures, arbitrary
/// color blocks, fictitious storage metrics or simulated library content.
class MarbIllustration extends StatelessWidget {
  const MarbIllustration(this.space,{super.key,this.height=172});
  final MarbSpace space;
  final double height;
  @override Widget build(BuildContext context){
    final colors=Theme.of(context).colorScheme;
    return ExcludeSemantics(child:Container(
      height:height,width:double.infinity,
      decoration:BoxDecoration(color:colors.surfaceContainer,
        border:Border.all(color:colors.outlineVariant),
        borderRadius:BorderRadius.circular(22)),
      clipBehavior:Clip.antiAlias,
      child:RepaintBoundary(child:CustomPaint(painter:_SpaceArt(space,colors)))));
  }
}
class _ArtBoard {
  _ArtBoard(this.canvas,this.colors);
  final Canvas canvas;
  final ColorScheme colors;
  Color get ink=>colors.onSurface;
  Color get paper=>colors.surface;
  Color get muted=>colors.onSurfaceVariant;
  Color get edge=>colors.outlineVariant;
  Color get shade=>colors.surfaceContainerHigh;
  Color get soft=>colors.surfaceContainer;
  Paint fill(Color color)=>Paint()..color=color;
  Paint stroke(Color color,[double width=1.8])=>Paint()..color=color
    ..style=PaintingStyle.stroke..strokeWidth=width
    ..strokeCap=StrokeCap.round..strokeJoin=StrokeJoin.round;
  RRect rounded(double x,double y,double w,double h,[double radius=10])=>
    RRect.fromRectAndRadius(Rect.fromLTWH(x,y,w,h),Radius.circular(radius));
  void rect(double x,double y,double w,double h,Color color,[double radius=10])=>
    canvas.drawRRect(rounded(x,y,w,h,radius),fill(color));
  void outline(double x,double y,double w,double h,[double radius=10,Color? color])=>
    canvas.drawRRect(rounded(x,y,w,h,radius),stroke(color??ink));
  void card(double x,double y,double w,double h,{double radius=12,Color? color}){
    rect(x+3,y+5,w,h,edge,radius);rect(x,y,w,h,color??paper,radius);
    outline(x,y,w,h,radius);
  }
  void line(double x1,double y1,double x2,double y2,[Color? color,double width=1.8])=>
    canvas.drawLine(Offset(x1,y1),Offset(x2,y2),stroke(color??ink,width));
  void dot(double x,double y,double r,[Color? color])=>
    canvas.drawCircle(Offset(x,y),r,fill(color??ink));
  void path(Path path,{Color? color,bool filled=false,double width=1.8})=>
    canvas.drawPath(path,filled?fill(color??ink):stroke(color??ink,width));
  void glyph(MarbSpace space,double x,double y,double size,[Color? color]){
    canvas.save();canvas.translate(x,y);canvas.scale(size/24,size/24);
    _paintGlyph(canvas,space,color??ink,1.65);canvas.restore();
  }
  void dotted(double x,double y,double end){
    for(var n=x;n<=end;n+=8){dot(n,y,1.45,muted);}
  }
  void photo(double x,double y,double w,double h){
    // Abstract contours indicate an image, not an invented personal photo.
    final bounds=rounded(x,y,w,h,7);
    canvas.drawRRect(bounds,fill(shade));canvas.save();canvas.clipRRect(bounds);
    dot(x+w*.72,y+h*.24,h*.085,muted);
    path(Path()..moveTo(x,y+h)..lineTo(x,y+h*.7)
      ..quadraticBezierTo(x+w*.23,y+h*.21,x+w*.43,y+h*.58)
      ..quadraticBezierTo(x+w*.63,y+h*.86,x+w*.83,y+h*.47)
      ..lineTo(x+w,y+h*.65)..lineTo(x+w,y+h)..close(),
      color:muted,filled:true);
    path(Path()..moveTo(x,y+h*.85)..quadraticBezierTo(x+w*.42,y+h*.52,x+w,y+h*.92)
      ..lineTo(x+w,y+h)..lineTo(x,y+h)..close(),color:ink,filled:true);
    canvas.restore();
  }
}
class _SpaceArt extends CustomPainter {
  const _SpaceArt(this.space,this.colors);
  final MarbSpace space;
  final ColorScheme colors;
  @override void paint(Canvas canvas,Size size){
    if(size.isEmpty)return;
    final scale=math.min(size.width/400,size.height/190);
    canvas.save();canvas.translate((size.width-400*scale)/2,(size.height-190*scale)/2);canvas.scale(scale);
    final a=_ArtBoard(canvas,colors);
    // One common grounding line, rather than floating colored decorations.
    a.line(42,166,358,166,a.edge,1);
    switch(space){
      case MarbSpace.home:
        // Home computer and phone, joined by a private connection.
        a.card(66,51,157,52,radius:13);
        a.card(66,110,157,43,radius:13);
        paintMarbMark(canvas,const Rect.fromLTWH(79,59,36,36),colors.brightness);
        a.line(132,73,193,73,a.muted,2.4);a.line(132,85,174,85,a.edge,2.4);
        a.line(81,129,165,129,a.muted,2.4);a.dot(198,132,3.1);
        a.dotted(231,104,271);
        a.card(279,24,69,140,radius:15);
        a.rect(302,31,23,3,a.muted,2);
        a.rect(287,45,53,110,a.soft,8);
        a.photo(292,51,43,32);
        a.glyph(MarbSpace.drive,292,91,18);
        a.line(315,96,332,96,a.muted,2);a.line(315,103,326,103,a.edge,2);
        a.glyph(MarbSpace.media,292,119,18);
        a.line(315,124,332,124,a.muted,2);a.line(315,131,326,131,a.edge,2);
        break;
      case MarbSpace.photos:
        // Contact sheet and a single image viewer.
        a.card(49,35,197,121,radius:13);
        a.rect(59,45,177,13,a.soft,5);a.line(66,51,112,51,a.muted,2);
        a.photo(59,65,84,42);a.photo(151,65,85,42);
        a.photo(59,113,84,32);a.photo(151,113,85,32);
        a.card(259,18,86,145,radius:15);
        a.rect(287,25,30,3,a.muted,2);a.photo(268,42,68,84);
        a.glyph(MarbSpace.photos,294,134,18);
        break;
      case MarbSpace.drive:
        // Two documents emerging from a substantial folder.
        a.card(213,24,89,121,radius:9);
        a.path(Path()..moveTo(283,24)..lineTo(283,43)..lineTo(302,43),color:a.muted);
        for(var i=0;i<4;i++){a.line(224,57.0+i*13,285.0-i*6,57.0+i*13,a.muted,2);}
        a.card(131,37,89,109,radius:9);
        a.line(144,51,199,51,a.muted,2);a.line(144,62,191,62,a.edge,2);
        a.path(Path()..moveTo(78,89)..quadraticBezierTo(78,80,88,80)
          ..lineTo(146,80)..lineTo(159,91)..lineTo(288,91)
          ..quadraticBezierTo(302,91,302,103)..lineTo(302,146)
          ..quadraticBezierTo(302,158,290,158)..lineTo(89,158)
          ..quadraticBezierTo(78,158,78,146)..close(),color:a.shade,filled:true);
        a.path(Path()..moveTo(78,89)..quadraticBezierTo(78,80,88,80)
          ..lineTo(146,80)..lineTo(159,91)..lineTo(288,91)
          ..quadraticBezierTo(302,91,302,103)..lineTo(302,146)
          ..quadraticBezierTo(302,158,290,158)..lineTo(89,158)
          ..quadraticBezierTo(78,158,78,146)..close());
        a.line(79,104,301,104);a.glyph(MarbSpace.drive,176,112,29);
        break;
      case MarbSpace.media:
        // A living-room display and compact audio controls.
        a.card(47,32,235,123,radius:13);
        a.rect(55,40,219,93,a.shade,8);
        a.rect(64,49,201,75,a.ink,6);
        canvas.drawCircle(const Offset(164,87),21,a.stroke(a.paper,1.8));
        a.path(Path()..moveTo(157,76)..lineTo(174,87)..lineTo(157,98)..close(),
          color:a.paper,filled:true);
        a.line(66,143,202,143,a.edge,3);a.line(66,143,133,143,a.ink,3);a.dot(133,143,3.8);
        a.line(164,155,164,164);a.line(145,165,183,165);
        a.card(294,56,52,99,radius:12);
        a.glyph(MarbSpace.media,307,68,26);
        for(var i=0;i<5;i++){final h=[9.0,20.0,29.0,16.0,10.0][i];a.line(305.0+i*7,126-h/2,305.0+i*7,126+h/2,a.muted,2);}
        break;
      case MarbSpace.transfers:
        // Transfer direction is shown by the same glyph used in navigation.
        a.card(59,49,100,105,radius:13);a.card(241,49,100,105,radius:13);
        a.glyph(MarbSpace.drive,95,60,29);a.glyph(MarbSpace.photos,277,60,29);
        for(final x in [71.0,253.0]){
          a.rect(x,109,76,6,a.shade,3);a.rect(x,109,43,6,a.muted,3);
          a.line(x,128,x+61,128,a.edge,2);a.line(x,138,x+43,138,a.edge,2);
        }
        a.glyph(MarbSpace.transfers,180,77,40);break;
    }
    canvas.restore();
  }
  @override bool shouldRepaint(covariant _SpaceArt oldDelegate)=>
    oldDelegate.space!=space||oldDelegate.colors!=colors;
}

class MarbBrand extends StatelessWidget {
  const MarbBrand({super.key});
  @override Widget build(BuildContext context)=>Row(mainAxisSize:MainAxisSize.min,children:[
    const MarbMark(size:34),const SizedBox(width:10),
    Flexible(child:Text('Marb',maxLines:1,overflow:TextOverflow.ellipsis,
      style:Theme.of(context).textTheme.titleLarge?.copyWith(fontWeight:FontWeight.w800,letterSpacing:-.7))),
  ]);
}

/// Wrapping action label: narrow phones and large system type must never
/// clip the action or reduce the user's chosen text scale.
class MarbAction extends StatelessWidget {
  const MarbAction({super.key,required this.label,required this.onPressed,
    this.icon,this.primary=true});
  final String label;
  final VoidCallback? onPressed;
  final IconData? icon;
  final bool primary;
  @override Widget build(BuildContext context){
    final content=Row(mainAxisSize:MainAxisSize.min,mainAxisAlignment:MainAxisAlignment.center,children:[
      if(icon!=null)...[Icon(icon,size:21),const SizedBox(width:10)],
      Flexible(child:Text(label,textAlign:TextAlign.center,softWrap:true)),
    ]);
    return primary?FilledButton(onPressed:onPressed,child:content):
      OutlinedButton(onPressed:onPressed,child:content);
  }
}
class MarbSectionTitle extends StatelessWidget {
  const MarbSectionTitle(this.title,{super.key,this.subtitle});
  final String title;
  final String? subtitle;
  @override Widget build(BuildContext context)=>Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
    Semantics(header:true,child:Text(title,style:Theme.of(context).textTheme.headlineMedium)),
    if(subtitle!=null)...[const SizedBox(height:8),Text(subtitle!,style:Theme.of(context).textTheme.bodyLarge?.copyWith(color:Theme.of(context).colorScheme.onSurfaceVariant))],
  ]);
}
class MarbSpaceTile extends StatelessWidget {
  const MarbSpaceTile(this.space,{super.key,required this.onTap,this.status});
  final MarbSpace space;
  final VoidCallback onTap;
  final String? status;
  @override Widget build(BuildContext context){
    final colors=Theme.of(context).colorScheme;
    return Card(child:InkWell(borderRadius:BorderRadius.circular(20),onTap:onTap,
      child:Padding(padding:const EdgeInsets.all(16),child:Row(children:[
        Container(width:48,height:48,decoration:BoxDecoration(color:colors.surfaceContainerHigh,borderRadius:BorderRadius.circular(13)),
          child:Center(child:MarbSpaceIcon(space,color:colors.onSurface,size:25))),
        const SizedBox(width:14),
        Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(space.title,style:Theme.of(context).textTheme.titleMedium),const SizedBox(height:3),
          Text(space.detail,style:TextStyle(color:colors.onSurfaceVariant)),
          if(status!=null)...[const SizedBox(height:4),Text(status!,style:Theme.of(context).textTheme.labelMedium)],
        ])),const Icon(Icons.chevron_right_rounded),
      ]))));
  }
}

/// One composition for the home hero and the setup guide.
class MarbWelcomeArtwork extends StatelessWidget {
  const MarbWelcomeArtwork({super.key});
  @override Widget build(BuildContext context)=>const AspectRatio(
    aspectRatio:2.12,child:MarbIllustration(MarbSpace.home));
}
class _ExploreTile extends StatelessWidget {
  const _ExploreTile({required this.space,required this.onTap,required this.compact});
  final MarbSpace space;
  final VoidCallback onTap;
  final bool compact;
  @override Widget build(BuildContext context){
    if(compact)return MarbSpaceTile(space,onTap:onTap);
    final t=Theme.of(context),c=t.colorScheme;
    return Material(color:c.surface,shape:RoundedRectangleBorder(
      borderRadius:BorderRadius.circular(17),side:BorderSide(color:c.outlineVariant)),
      clipBehavior:Clip.antiAlias,child:InkWell(onTap:onTap,child:Padding(
        padding:const EdgeInsets.fromLTRB(12,14,12,12),child:Column(
          crossAxisAlignment:CrossAxisAlignment.start,children:[
            Container(width:42,height:42,decoration:BoxDecoration(
              color:c.surfaceContainer,
              borderRadius:BorderRadius.circular(13)),
              child:Center(child:MarbSpaceIcon(space,color:c.onSurface,size:24))),
            const SizedBox(height:10),
            Text(space.title,style:t.textTheme.titleMedium),
            const SizedBox(height:4),
            Text(switch(space){MarbSpace.photos=>'Memories',MarbSpace.drive=>'Your files',
              MarbSpace.media=>'Entertainment',_=>space.detail},style:t.textTheme.bodySmall),
          ]))));
  }
}
class MarbWelcome extends StatelessWidget {
  const MarbWelcome({super.key,required this.onConnect,required this.onSetup,required this.onExplore});
  final VoidCallback onConnect,onSetup;
  final ValueChanged<int> onExplore;
  @override Widget build(BuildContext context){
    final t=Theme.of(context),c=t.colorScheme;
    final largeText=MediaQuery.textScalerOf(context).scale(1)>=1.35;
    final intro=Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      Text('YOUR PRIVATE CLOUD',style:t.textTheme.labelSmall?.copyWith(
        color:c.onSurfaceVariant,letterSpacing:1.6,fontWeight:FontWeight.w700)),
      const SizedBox(height:8),
      Semantics(header:true,child:Text('Your digital life, at home.',
        style:t.textTheme.headlineLarge?.copyWith(fontSize:36,letterSpacing:-1.5))),
      const SizedBox(height:12),
      Text('Photos, files and entertainment. All in one place, on a computer you own.',
        style:t.textTheme.bodyLarge?.copyWith(color:c.onSurfaceVariant)),
    ]);
    return LayoutBuilder(builder:(context,limits){
      final wide=limits.maxWidth>=620&&!largeText;
      final compact=limits.maxWidth<310||largeText;
      return Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        if(wide)Row(crossAxisAlignment:CrossAxisAlignment.center,children:[
          Expanded(child:intro),const SizedBox(width:24),
          const Expanded(child:MarbWelcomeArtwork()),
        ])else...[intro,const SizedBox(height:6),const MarbWelcomeArtwork()],
        const SizedBox(height:16),
        MarbAction(key:const ValueKey('welcome-connect'),onPressed:onConnect,
          icon:Icons.qr_code_scanner,label:'Connect my phone'),
        const SizedBox(height:10),
        MarbAction(key:const ValueKey('welcome-setup'),onPressed:onSetup,primary:false,
          icon:Icons.computer_outlined,label:'Set up a home computer'),
        const SizedBox(height:14),
        Text('No server yet? The setup guide explains what you need.',
          textAlign:TextAlign.center,style:t.textTheme.bodySmall?.copyWith(color:c.onSurfaceVariant)),
        const SizedBox(height:28),
        Semantics(header:true,child:Text('Explore your cloud',style:t.textTheme.titleLarge)),
        const SizedBox(height:12),
        if(compact)for(final entry in [(MarbSpace.photos,1),(MarbSpace.drive,2),(MarbSpace.media,3)])...[
          _ExploreTile(space:entry.$1,compact:true,onTap:()=>onExplore(entry.$2)),const SizedBox(height:8),
        ]else Row(crossAxisAlignment:CrossAxisAlignment.start,children:[
          for(final entry in [(MarbSpace.photos,1),(MarbSpace.drive,2),(MarbSpace.media,3)])...[
            if(entry.$2!=1)const SizedBox(width:9),
            Expanded(child:_ExploreTile(space:entry.$1,compact:false,onTap:()=>onExplore(entry.$2))),
          ],
        ]),
      ]);
    });
  }
}

class MarbSpaceLanding extends StatelessWidget {
  const MarbSpaceLanding(this.space,{super.key,required this.reason,required this.actionLabel,required this.onAction,this.secondaryLabel,this.onSecondary});
  final MarbSpace space;
  final String reason,actionLabel;
  final VoidCallback? onAction,onSecondary;
  final String? secondaryLabel;
  @override Widget build(BuildContext context)=>Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
    MarbIllustration(space),const SizedBox(height:24),
    MarbSectionTitle(space.headline,subtitle:space.description),
    const SizedBox(height:24),
    Text(reason,style:Theme.of(context).textTheme.bodyLarge?.copyWith(
      color:Theme.of(context).colorScheme.onSurfaceVariant)),
    const SizedBox(height:18),
    if(onAction!=null)MarbAction(label:actionLabel,onPressed:onAction),
    if(secondaryLabel!=null&&onSecondary!=null)...[
      const SizedBox(height:10),
      MarbAction(label:secondaryLabel!,onPressed:onSecondary,primary:false),
    ],
  ]);
}

/// Works completely offline; pairing is only invoked by the explicit button.
class MarbSetupGuide extends StatelessWidget {
  const MarbSetupGuide({super.key,required this.pairingAvailable,required this.onInvitation});
  final bool pairingAvailable;
  final VoidCallback onInvitation;
  @override Widget build(BuildContext context)=>ListView(padding:const EdgeInsets.fromLTRB(24,12,24,32),children:[
    const MarbIllustration(MarbSpace.home,height:180),const SizedBox(height:24),
    const MarbSectionTitle('Set up your own cloud',subtitle:'You only need one computer at home to get started. It stores your files; your phone connects to it.'),
    const SizedBox(height:24),
    for(final step in const [
      ('1','Get the computer ready','Install and start a compatible Marb server on Windows or Linux. The computer must remain on while you access its files.'),
      ('2','Connect to your home network','Use the same Wi-Fi or wired home network for your first connection. Remote access can be configured separately.'),
      ('3','Get an invitation','Ask the person who set up Marb to create a device invitation using a trusted administrator session.'),
      ('4','Connect your phone','Scan or paste that invitation. Check the server identity and compare the approval code before approving.'),
    ])...[
      Row(crossAxisAlignment:CrossAxisAlignment.start,children:[
        CircleAvatar(radius:19,backgroundColor:Theme.of(context).colorScheme.primaryContainer,
          foregroundColor:Theme.of(context).colorScheme.onPrimaryContainer,child:Text(step.$1)),
        const SizedBox(width:14),Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(step.$2,style:Theme.of(context).textTheme.titleMedium),const SizedBox(height:5),Text(step.$3),
        ])),
      ]),const SizedBox(height:20),
    ],
    const MarbNotice('Development preview: a released computer installer is not bundled with this mobile app. Use a compatible test server and nonessential files.'),
    const SizedBox(height:18),
    if(pairingAvailable)MarbAction(onPressed:onInvitation,icon:Icons.qr_code_scanner,label:'I have an invitation')
    else const MarbNotice('Device pairing is not included in this build. Install a complete Marb build to connect.'),
  ]);
}
