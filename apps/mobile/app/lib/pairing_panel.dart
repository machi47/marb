import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';
import 'connection_port.dart';
import 'shell_controller.dart';

class PairingPanel extends StatefulWidget {
  const PairingPanel({super.key,required this.port,required this.onEnrolled});
  final ConnectionPort port;
  final Future<void> Function(TrustedAccount) onEnrolled;
  @override State<PairingPanel> createState()=>_PairingPanelState();
}
class _PairingPanelState extends State<PairingPanel>{
  final _offer=TextEditingController(),_name=TextEditingController(text:'Marb mobile');
  PairInvitation? _invitation;
  PairClaim? _claim;
  bool _busy=false,_approved=false,_confirmed=false;
  String? _message;
  int _epoch=0;
  Future<void> _run(Future<void> Function(int) action) async{
    if(_busy)return;
    final epoch=_epoch;
    setState((){_busy=true;_message=null;});
    try{await action(epoch);}
    catch(e){if(mounted&&epoch==_epoch)setState(()=>_message=safeMessage(e));}
    finally{if(mounted&&epoch==_epoch)setState(()=>_busy=false);}
  }
  bool _current(int e)=>mounted&&e==_epoch;
  void _reset(){
    _epoch++;widget.port.cancelPairing();_offer.clear();
    setState((){_invitation=null;_claim=null;_busy=false;_approved=false;_confirmed=false;_message=null;});
  }
  Future<void> _inspect()=>_run((e) async{
    final raw=_offer.text.trim();_offer.clear();
    final offer=await widget.port.inspect(raw);
    if(_current(e))setState(()=>_invitation=offer);
  });
  Future<void> _start()=>_run((e)async{
    final invite=_invitation;
    if(invite==null||!_confirmed)return;
    setState((){_invitation=null;_confirmed=false;});
    try {
      final claim=await widget.port.claim(invite,_name.text.trim());
      if(_current(e))setState(()=>_claim=claim);
    }catch(_){throw const MarbApiException(0,'Claim result could not be confirmed. Request a new invitation.');}
  });
  Future<void> _poll()=>_run((e)async{
    final claim=_claim;if(claim==null)return;
    final approval=await widget.port.poll(claim);
    if(_current(e))setState((){_approved=approval==PairApproval.approved;_message=switch(approval){PairApproval.waiting=>'Waiting for the inviter to approve your comparison code.',PairApproval.approved=>'Invitation approved. You can finish pairing once.',PairApproval.rejected=>'Invitation rejected. Cancel and request a new offer.'};});
  });
  Future<void> _redeem()=>_run((e)async{
    final claim=_claim;if(claim==null||!_approved)return;
    // One-shot even if server response is lost. No retry of this claim.
    setState((){_claim=null;_approved=false;_confirmed=false;});
    try{
      final account=await widget.port.redeem(claim);
      if(_current(e))await widget.onEnrolled(account);
    }catch(_){throw const MarbApiException(0,'Pairing result could not be confirmed. Request a new offer; the inviter may need to revoke an orphaned device.');}
  });
  @override void dispose(){_epoch++;widget.port.cancelPairing();_offer.dispose();_name.dispose();super.dispose();}
  @override Widget build(BuildContext context){
    final invitation=_invitation,claim=_claim;
    return MarbPanel(title:'Pair this device',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      if(!widget.port.available)const Text('The trusted pairing adapter is unavailable in this build. No credentials will be accepted.')
      else ...[
        if(invitation==null&&claim==null)...[
          const Text('Request an invitation from a trusted Marb administrator. Paste the invitation JSON from that device. QR scanning is not connected in this build.'),
          const SizedBox(height:12),
          TextField(controller:_offer,obscureText:true,enableSuggestions:false,autocorrect:false,maxLength:4096,decoration:const InputDecoration(labelText:'Invitation JSON',counterText:''),enabled:!_busy),
          const SizedBox(height:8),FilledButton(onPressed:_busy?null:_inspect,child:const Text('Inspect invitation')),
        ],
        if(invitation!=null)...[
          const Text('Confirm this address and certificate fingerprint with the trusted inviter before sending the claim.'),
          SelectableText(invitation.origin.toString()),SelectableText(invitation.fingerprint),
          Text('Expires: ${invitation.expiresAt.toLocal()}'),
          CheckboxListTile(value:_confirmed,onChanged:_busy?null:(value)=>setState(()=>_confirmed=value??false),title:const Text('I verified the address and fingerprint with the inviter.')),
          TextField(controller:_name,maxLength:80,decoration:const InputDecoration(labelText:'Device name'),enabled:!_busy),
          FilledButton(onPressed:_busy||!_confirmed?null:_start,child:const Text('Claim invitation')),
        ],
        if(claim!=null)...[
          const Text('Compare this six-digit code on both devices before the inviter approves.'),
          Semantics(label:'Comparison code ${claim.code.split('').join(' ')}',child:SelectableText(claim.code,style:Theme.of(context).textTheme.headlineMedium)),
          Text('Expires: ${claim.expiresAt.toLocal()}'),
          OutlinedButton(onPressed:_busy?null:_poll,child:const Text('Check approval')),
          if(_approved)FilledButton(onPressed:_busy?null:_redeem,child:const Text('Finish pairing')),
        ],
        if(_busy)const LinearProgressIndicator(semanticsLabel:'Pairing request in progress'),
        if(invitation!=null||claim!=null||_busy)TextButton(onPressed:_reset,child:const Text('Cancel pairing')),
        if(_message!=null)MarbNotice(_message!),
      ]
    ]));
  }
}
