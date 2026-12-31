// The header can already have keyboard focus before React attaches its listeners.
// Record one pending intent, never any search text. The loader takes over once.
export const searchBootstrap = `(function(){
  var pending=false;
  function open(){pending=true}
  function key(e){
    if(e.key==="Escape"){pending=false;return}
    var el=e.target;
    if((e.ctrlKey||e.metaKey)&&!e.altKey&&!e.shiftKey&&!e.isComposing&&e.key.toLowerCase()==="k"&&
      !el.isContentEditable&&!/^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName)){
      e.preventDefault();open()
    }
  }
  window.addEventListener("keydown",key);
  window.addEventListener("trn:open-command-palette",open);
  window.takePendingSearch=function(){
    window.removeEventListener("keydown",key);
    window.removeEventListener("trn:open-command-palette",open);
    delete window.takePendingSearch;
    return pending
  }
})();`;
