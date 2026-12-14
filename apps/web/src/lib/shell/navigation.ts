export const navigation=[
  {id:'home',label:'Home',icon:'⌂'},
  {id:'photos',label:'Photos',icon:'▧',capability:'photos'},
  {id:'drive',label:'Drive',icon:'▱',capability:'files'},
  {id:'media',label:'Media',icon:'▷',capability:'media'},
  {id:'transfers',label:'Transfers',icon:'⇅'},
  {id:'settings',label:'Settings',icon:'⚙'}
] as const;
export type RouteId = typeof navigation[number]['id'];
export function routeFromHash(hash:string):RouteId|null {
  const value=hash.slice(1);
  return navigation.find(n=>n.id===value)?.id??null;
}
