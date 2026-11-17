from pathlib import Path
import subprocess,tempfile,os,re,math,statistics,csv,json
root=Path('/workspace/Polar.DB/benchmarks/results/index-evolution/20261117T112503Z-094270d1')
rowsout=[]
for rows in [10000,50000]:
 for b in [1,2,3]:
  order=['old-cached','old-cached-alloc'] if b%2 else ['old-cached-alloc','old-cached']
  for engine in order:
   dll=root/'_build'/engine/'benchmarks/src/IndexEvolutionDirect/bin/Release/net10.0/IndexEvolutionDirect.dll'
   with tempfile.TemporaryDirectory(dir=root,prefix='micro_') as td:
    env=os.environ.copy();env['INDEX_EVOLUTION_SHA']=engine
    run=subprocess.run(['dotnet',str(dll),str(Path(td)/'data'),str(rows),'3000','777'],capture_output=True,text=True,env=env,timeout=90)
    if run.returncode:raise RuntimeError(run.stderr)
    vals=dict(re.findall(r'([a-z_]+)=([^ ]+)',next(x for x in run.stdout.splitlines() if x.startswith('RESULT'))))
    row={'rows':rows,'block':b,'engine':engine,'ms':float(vals['lookup_ms']),'checksum':vals['checksum']}
    rowsout.append(row);print(row,flush=True)
  assert len({x['checksum'] for x in rowsout if x['rows']==rows and x['block']==b})==1
with (root/'micro_allocation_results.csv').open('w',newline='') as f:
 w=csv.DictWriter(f,fieldnames=rowsout[0]);w.writeheader();w.writerows(rowsout)
summary={}
for rows in [10000,50000]:
 ratios=[]
 for b in [1,2,3]:
  vals={x['engine']:x['ms'] for x in rowsout if x['rows']==rows and x['block']==b}
  ratios.append(vals['old-cached-alloc']/vals['old-cached'])
 summary[str(rows)]={'cached_alloc_over_cached':ratios,'geometric_mean':math.exp(statistics.mean(map(math.log,ratios)))}
(root/'micro_allocation_summary.json').write_text(json.dumps(summary,indent=2))
print('SUMMARY',json.dumps(summary,indent=2),flush=True)
