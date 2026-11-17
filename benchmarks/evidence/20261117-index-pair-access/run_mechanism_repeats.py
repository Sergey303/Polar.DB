from pathlib import Path
import subprocess,tempfile,os,csv,re,statistics,math,json
root=Path('/workspace/Polar.DB/benchmarks/results/index-evolution/20261117T112503Z-094270d1')
records=[]
for rows in [10000,50000]:
 for block in [1,2,3]:
  order=['old','old-cached','new'] if block%2 else ['new','old-cached','old']
  for engine in order:
   dll=root/'_build'/engine/'benchmarks/src/IndexEvolutionDirect/bin/Release/net10.0/IndexEvolutionDirect.dll'
   with tempfile.TemporaryDirectory(prefix='_micro_verify_',dir=root) as td:
    env=os.environ.copy();env['INDEX_EVOLUTION_SHA']=engine
    out=subprocess.run(['dotnet',str(dll),str(Path(td)/'db'),str(rows),'3000','777'],capture_output=True,text=True,env=env,timeout=90)
    if out.returncode: raise RuntimeError(out.stdout+' '+out.stderr)
    line=next(t for t in out.stdout.splitlines() if t.startswith('RESULT'))
    vals=dict(re.findall(r'([a-z_]+)=([^ ]+)',line))
    if vals['verified']!='true': raise RuntimeError('Failed: '+line)
    record={'rows':rows,'block':block,'engine':engine,'lookup_ms':float(vals['lookup_ms']),'build_ms':float(vals['index_build_ms']),'checksum':vals['checksum']}
    records.append(record)
    print('RESULT',record,flush=True)
  assert len({r['checksum'] for r in records if r['rows']==rows and r['block']==block})==1
with (root/'micro_mechanism_results.csv').open('w',newline='') as f:
 writer=csv.DictWriter(f,fieldnames=records[0].keys());writer.writeheader();writer.writerows(records)
summary={}
for rows in [10000,50000]:
 block=[{r['engine']:r for r in records if r['rows']==rows and r['block']==i} for i in [1,2,3]]
 ratios=[b['old']['lookup_ms']/b['old-cached']['lookup_ms'] for b in block]
 rnew=[b['old']['lookup_ms']/b['new']['lookup_ms'] for b in block]
 summary[rows]={'old_vs_cached_ratio':ratios,'gmean_old_vs_cached':math.exp(statistics.mean(map(math.log,ratios))),'old_vs_new_ratio':rnew,'gmean_old_vs_new':math.exp(statistics.mean(map(math.log,rnew))),'cached_build_ms':[b['old-cached']['build_ms'] for b in block]}
print('SUMMARY',json.dumps(summary,ensure_ascii=False,indent=2),flush=True)
(root/'micro_mechanism_summary.json').write_text(json.dumps(summary,ensure_ascii=False,indent=2))
