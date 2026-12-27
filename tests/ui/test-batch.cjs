const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');
(async()=>{for(const file of ['app.html','import.html']){
 const nodes={},pending=[],calls=[];let state='Running';
 const element=()=>({value:'',textContent:'',hidden:false,listeners:{},replaceChildren(){},appendChild(){},append(){},addEventListener(e,f){this.listeners[e]=f;}});
 const get=id=>nodes[id]??=(element());const page=element();page.querySelector=id=>get(id.slice(1));
 get('metadata').value=get('siMetadata').value='library';
 let js=fs.readFileSync(__dirname+'/../../src/ScopedImport/'+file,'utf8').match(/<script>([\s\S]*?)<\/script>/)[1];
 js=js.replace('controls();})();',`globalThis.test={start:async()=>{ready=true;trackingKey='test';selectedPaths=['A','B','C'];batch=selectedPaths.map(path=>({path,state:'等待',done:false}));batchIndex=-1;await nextBatch();},poll,items:()=>batch};controls();})();`);
 const response=route=>route.includes('Operations/')?{State:state,Message:'result',Created:[],Skipped:[],Warnings:[],Movies:[]}:{OperationId:'id'+calls.length};
 class XHR{open(method,url){this.url=url;}setRequestHeader(){}send(body){calls.push({url:this.url,body});this.status=200;this.responseText=JSON.stringify(response(this.url));this.onload();}}
 const ctx={URL,location:{href:'http://localhost/ScopedImport/App'},document:{getElementById:get,querySelector:()=>page,createElement:element},sessionStorage:{setItem(){},getItem(){return null},removeItem(){}},setTimeout:f=>{pending.push(f);return 1},clearTimeout(){},XMLHttpRequest:XHR,ApiClient:{serverAddress:()=> 'http://localhost',serverId:()=> 'server',getUrl:x=>x,ajax:async r=>{calls.push({url:r.url,body:r.data});return response(r.url);}}};
 vm.runInNewContext(js,ctx);await ctx.test.start();await new Promise(setImmediate);
 const posts=()=>calls.filter(x=>x.body);assert.equal(posts().length,1);
 pending.length=0;state='Rejected';await ctx.test.poll();state='Running';await pending.shift()();await new Promise(setImmediate);assert.equal(posts().length,2);
 pending.length=0;state='Completed';await ctx.test.poll();state='Running';await pending.shift()();await new Promise(setImmediate);assert.equal(posts().length,3);
 assert.equal(ctx.test.items()[0].state,'失败');console.log('PASS queue: '+file+' waits for terminal state and continues after failure');
}})().catch(e=>{console.error(e);process.exitCode=1});

