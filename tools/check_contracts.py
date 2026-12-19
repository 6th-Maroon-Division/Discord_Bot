#!/usr/bin/env python3
"""Validate fake-adapter outbound requests against the unmodified website OpenAPI."""
import json, pathlib, re, sys, urllib.parse, yaml, jsonschema
root=pathlib.Path(__file__).resolve().parents[1]
spec_path=pathlib.Path(sys.argv[2]) if len(sys.argv)>2 else root/'discord-bot-handoff-2026-10-04/openapi.yaml'
spec=yaml.safe_load(spec_path.read_text())
requests=json.loads(pathlib.Path(sys.argv[1] if len(sys.argv)>1 else '/tmp/sixmd-contract-requests.json').read_text())
resolver=jsonschema.RefResolver.from_schema(spec)
failures=[]
for i,request in enumerate(requests):
 url=urllib.parse.urlsplit('/'+request['path']); operation=None; path_values={}
 for template, routes in sorted(spec['paths'].items(), key=lambda item:item[0].count('{')):
  names=re.findall(r'\{([^}]+)\}',template)
  pattern=re.sub(r'\{[^}]+\}',r'([^/]+)',template)
  match=re.fullmatch(pattern,url.path)
  if match:
   operation=routes.get(request['method'].lower());path_values=dict(zip(names,match.groups()));break
 if operation is None:failures.append(f'{i}: unknown operation {request["method"]} {url.path}');continue
 try:
  parameters=operation.get('parameters',[])
  query=urllib.parse.parse_qs(url.query,keep_blank_values=True)
  declared={p['name']:p for p in parameters if p.get('in')=='query'}
  if set(query)-set(declared):raise ValueError('undeclared query parameter')
  if any(len(v)!=1 for v in query.values()):raise ValueError('duplicate query parameter')
  for p in parameters:
   raw=path_values.get(p['name']) if p.get('in')=='path' else request.get('idempotencyKey') if p.get('in')=='header' and p['name'].lower()=='idempotency-key' else query.get(p['name'],[None])[0]
   if raw is None:
    if p.get('required'):raise ValueError('missing parameter '+p['name'])
    continue
   schema=p.get('schema',{});value=raw
   if schema.get('type')=='integer':value=int(raw)
   # Path segments arrive as text even for an integer branch of an integer-or-literal schema.
   elif p.get('in')=='path' and re.fullmatch(r'[1-9][0-9]*',raw) and any(option.get('type')=='integer' for option in schema.get('anyOf',[])):
    value=int(raw)
   elif schema.get('type')=='boolean':value={'true':True,'false':False}[raw]
   jsonschema.Draft202012Validator(schema,resolver=resolver).validate(value)
  body=operation.get('requestBody')
  if body and request['body'] is not None:
   schema=body['content']['application/json']['schema']
   jsonschema.Draft202012Validator(schema,resolver=resolver).validate(request['body'])
  elif body and body.get('required') and request['body'] is None:raise ValueError('missing body')
 except (jsonschema.ValidationError,ValueError,KeyError) as e:failures.append(f'{i}: {request["method"]} {url.path}: {str(e).splitlines()[0]}')
for failure in failures:print('FAIL '+failure)
print(f'{len(requests)-len(failures)}/{len(requests)} outbound fake requests match website OpenAPI (no live deployment verification)')
raise SystemExit(bool(failures))
