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
  Color get accent => switch(this) {
    MarbSpace.home => const Color(0xff6569dc), MarbSpace.photos => const Color(0xffc67b94),
    MarbSpace.drive => const Color(0xff6999df), MarbSpace.media => const Color(0xffd8a36f),
    MarbSpace.transfers => const Color(0xff8e8bcb),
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

/// Original, code-rendered editorial illustration; deliberately not a
/// screenshot, sample album, fabricated storage report, or live provider data.
class MarbIllustration extends StatelessWidget {
  const MarbIllustration(this.space,{super.key,this.height=172});
  final MarbSpace space;
  final double height;
  @override Widget build(BuildContext context) {
    final dark=Theme.of(context).brightness==Brightness.dark;
    return ExcludeSemantics(child:ClipRRect(
      borderRadius:BorderRadius.circular(24),
      child:ColoredBox(
        color:dark?Color.lerp(const Color(0xff0b0b0b),space.accent,.12)!:
          Color.lerp(const Color(0xfffafafa),space.accent,.13)!,
        child:SizedBox(height:height,width:double.infinity,
          child:CustomPaint(painter:_SpaceArt(space,dark))),
      ),
    ));
  }
}
class _SpaceArt extends CustomPainter {
  const _SpaceArt(this.space,this.dark);
  final MarbSpace space;
  final bool dark;
  @override void paint(Canvas c,Size size){
    final scale=math.min(size.width/400,size.height/200);
    c.save();c.translate((size.width-400*scale)/2,(size.height-200*scale)/2);c.scale(scale);
    final accent=space.accent;
    final ink=dark?const Color(0xffededfa):const Color(0xff222222);
    final paper=dark?const Color(0xff272727):const Color(0xfffefeff);
    final muted=Color.lerp(paper,accent,.38)!;
    final paint=Paint()..isAntiAlias=true;
    void rect(double x,double y,double w,double h,double r,Color color){
      paint.color=color;paint.style=PaintingStyle.fill;
      c.drawRRect(RRect.fromRectAndRadius(Rect.fromLTWH(x,y,w,h),Radius.circular(r)),paint);
    }
    void line(Offset a,Offset b,Color color,{double width=2.5}){
      paint.color=color;paint.strokeWidth=width;paint.strokeCap=StrokeCap.round;paint.style=PaintingStyle.stroke;
      c.drawLine(a,b,paint);paint.style=PaintingStyle.fill;
    }
    void dot(double x,double y,double radius,Color color){
      paint.color=color;paint.style=PaintingStyle.fill;c.drawCircle(Offset(x,y),radius,paint);
    }
    void path(Path p,Color color,{bool stroke=false}){
      paint.color=color;paint.strokeWidth=2.5;paint.strokeJoin=StrokeJoin.round;
      paint.strokeCap=StrokeCap.round;paint.style=stroke?PaintingStyle.stroke:PaintingStyle.fill;
      c.drawPath(p,paint);paint.style=PaintingStyle.fill;
    }
    void picture(double x,double y,double w,double h){
      rect(x,y,w,h,12,paper);rect(x+7,y+7,w-14,h-14,8,muted);
      dot(x+w*.72,y+h*.29,h*.095,Color.lerp(accent,Colors.white,.6)!);
      path(Path()..moveTo(x+9,y+h-11)..lineTo(x+w*.39,y+h*.36)
        ..lineTo(x+w*.62,y+h*.68)..lineTo(x+w*.78,y+h*.48)
        ..lineTo(x+w-9,y+h-11)..close(),accent);
    }
    void folder(double x,double y,double w,double h,Color color){
      rect(x,y+4,w*.48,24,9,color);rect(x,y+18,w,h-18,11,color);
      rect(x+6,y+30,w-12,h-36,8,Color.lerp(color,paper,.23)!);
    }
    dot(200,100,84,Color.lerp(paper,accent,.28)!);
    dot(57,48,5,accent);dot(340,151,4,accent);
    line(const Offset(51,143),const Offset(63,143),accent);
    line(const Offset(57,137),const Offset(57,149),accent);
    switch(space){
      case MarbSpace.home:
        // House outline around a computer and a linked phone.
        path(Path()..moveTo(82,87)..lineTo(199,19)..lineTo(316,87)
          ..moveTo(100,78)..lineTo(100,157)..lineTo(300,157)..lineTo(300,78),accent,stroke:true);
        rect(124,64,134,84,12,ink);rect(130,70,122,69,8,paper);
        rect(145,85,92,40,8,muted);line(const Offset(191,148),const Offset(191,163),ink,width:5);
        line(const Offset(170,165),const Offset(212,165),ink,width:5);
        rect(270,103,46,73,10,ink);rect(275,109,36,59,6,paper);
        dot(293,138,12,accent);path(Path()..moveTo(286,138)..lineTo(291,143)..lineTo(301,132),Colors.white,stroke:true);
        line(const Offset(257,120),const Offset(270,120),accent);break;
      case MarbSpace.photos:
        c.save();c.translate(200,100);c.rotate(-.16);picture(-112,-51,133,103);c.restore();
        c.save();c.translate(200,100);c.rotate(.13);picture(-5,-68,126,104);c.restore();
        picture(139,80,124,88);break;
      case MarbSpace.drive:
        folder(93,58,131,95,muted);rect(205,27,89,109,10,paper);
        line(const Offset(220,52),const Offset(277,52),accent);
        for(var i=0;i<3;i++){line(Offset(220,69.0+i*13),Offset(269.0-i*4,69.0+i*13),muted);}
        folder(147,83,153,87,accent);break;
      case MarbSpace.media:
        rect(73,48,92,117,11,muted);rect(237,36,90,125,11,muted);
        rect(117,25,166,144,16,ink);rect(123,31,154,132,11,paper);
        rect(134,43,132,96,8,accent);
        dot(200,91,25,Color.lerp(accent,paper,.56)!);
        path(Path()..moveTo(193,77)..lineTo(193,105)..lineTo(215,91)..close(),ink);
        line(const Offset(146,152),const Offset(231,152),muted);break;
      case MarbSpace.transfers:
        rect(119,35,72,129,15,paper);rect(209,35,72,129,15,paper);
        line(const Offset(155,131),const Offset(155,63),accent,width:8);
        path(Path()..moveTo(139,80)..lineTo(155,63)..lineTo(171,80),accent,stroke:true);
        line(const Offset(245,65),const Offset(245,132),accent,width:8);
        path(Path()..moveTo(229,115)..lineTo(245,132)..lineTo(261,115),accent,stroke:true);break;
    }
    c.restore();
  }
  @override bool shouldRepaint(covariant _SpaceArt oldDelegate)=>space!=oldDelegate.space||dark!=oldDelegate.dark;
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
        Container(width:48,height:48,decoration:BoxDecoration(color:Color.lerp(colors.surfaceContainer,space.accent,.27),borderRadius:BorderRadius.circular(14)),
          child:Icon(space.icon,color:colors.onSurface)),
        const SizedBox(width:14),
        Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(space.title,style:Theme.of(context).textTheme.titleMedium),const SizedBox(height:3),
          Text(space.detail,style:TextStyle(color:colors.onSurfaceVariant)),
          if(status!=null)...[const SizedBox(height:4),Text(status!,style:Theme.of(context).textTheme.labelMedium)],
        ])),const Icon(Icons.chevron_right_rounded),
      ]))));
  }
}

/// A single visual story: the three kinds of content are part of one home,
/// not separate providers the user needs to understand. The cat is the
/// original brand mark; the artwork contains no real or synthetic user files.
class MarbWelcomeArtwork extends StatelessWidget {
  const MarbWelcomeArtwork({super.key});
  @override Widget build(BuildContext context){
    final c=Theme.of(context).colorScheme;
    return ExcludeSemantics(child:AspectRatio(aspectRatio:1.82,child:LayoutBuilder(builder:(context,bounds){
      final scale=math.min(bounds.maxWidth/340,bounds.maxHeight/185);
      return Center(child:SizedBox(width:340*scale,height:185*scale,child:Stack(children:[
        Positioned.fill(child:CustomPaint(painter:_WelcomeLines(c))),
        Positioned(left:136*scale,top:55*scale,child:MarbMark(size:68*scale)),
        _artTile(MarbSpace.photos,26*scale,27*scale,scale,-.12,c),
        _artTile(MarbSpace.drive,244*scale,24*scale,scale,.10,c),
        _artTile(MarbSpace.media,226*scale,126*scale,scale,-.08,c),
        Positioned(left:65*scale,top:138*scale,child:Transform.rotate(angle:.12,
          child:Container(width:48*scale,height:24*scale,decoration:BoxDecoration(
            color:c.surfaceContainerHigh,borderRadius:BorderRadius.circular(9*scale)),
            child:Icon(Icons.devices_outlined,size:18*scale,color:c.onSurfaceVariant)))),
      ])));
    })));
  }
  Widget _artTile(MarbSpace space,double x,double y,double scale,double angle,ColorScheme c)=>
    Positioned(left:x,top:y,child:Transform.rotate(angle:angle,child:Container(
      width:66*scale,height:47*scale,alignment:Alignment.center,
      decoration:BoxDecoration(color:Color.lerp(c.surfaceContainer,space.accent,.26),
        borderRadius:BorderRadius.circular(13*scale),border:Border.all(color:c.outlineVariant)),
      child:Icon(space.icon,color:c.onSurface,size:28*scale))));
}
class _WelcomeLines extends CustomPainter {
  const _WelcomeLines(this.colors);
  final ColorScheme colors;
  @override void paint(Canvas canvas,Size size){
    canvas.save();canvas.scale(size.width/340,size.height/185);
    final fill=Paint()..color=colors.surfaceContainer;
    canvas.drawRRect(RRect.fromRectAndRadius(const Rect.fromLTWH(100,22,140,132),const Radius.circular(34)),fill);
    final outline=Paint()..color=colors.outlineVariant..style=PaintingStyle.stroke
      ..strokeWidth=1.6..strokeCap=StrokeCap.round..strokeJoin=StrokeJoin.round;
    final home=Path()..moveTo(110,65)..lineTo(170,17)..lineTo(230,65)
      ..moveTo(123,57)..lineTo(123,142)..lineTo(217,142)..lineTo(217,57);
    canvas.drawPath(home,outline);
    final threads=Path()..moveTo(92,50)..cubicTo(120,50,119,83,136,83)
      ..moveTo(204,81)..cubicTo(222,81,225,48,244,48)
      ..moveTo(204,109)..cubicTo(230,109,209,149,226,149)
      ..moveTo(113,149)..cubicTo(130,149,118,109,136,109);
    canvas.drawPath(threads,outline);
    canvas.restore();
  }
  @override bool shouldRepaint(covariant _WelcomeLines old)=>colors!=old.colors;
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
              color:Color.lerp(c.surfaceContainer,space.accent,.27),
              borderRadius:BorderRadius.circular(13)),
              child:Icon(space.icon,color:c.onSurface,size:24)),
            const SizedBox(height:12),
            Text(space.title,style:t.textTheme.titleMedium),
            const SizedBox(height:4),
            Text(switch(space){MarbSpace.photos=>'Memories',MarbSpace.drive=>'Your files',
              MarbSpace.media=>'Entertainment',_=>space.detail},style:t.textTheme.bodySmall),
          ])))));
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
