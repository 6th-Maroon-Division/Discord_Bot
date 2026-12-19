#!/usr/bin/env python3
"""Generate website-owned DTOs; no website implementation is copied."""
import pathlib, yaml
root=pathlib.Path(__file__).resolve().parents[1]
schemas=yaml.safe_load((root/'contracts/openapi.yaml').read_text())['components']['schemas']
names=['DiscordSettings','DiscordConfig','DiscordClaimedCommand','DiscordMember','DiscordCase','DiscordBulkRoleAction','DiscordBulkRolePage','DiscordAnnouncementReference','DiscordRoleMenu','DiscordMenuEntry','DiscordRetention']
out=['#nullable enable','// Generated from contracts/openapi.yaml by tools/generate_contracts.py.','using System.Text.Json;','using System.Text.Json.Serialization;','namespace SixMd.Bot;']
def typ(s):
 if 'anyOf' in s:return 'JsonElement?' if any(x.get('type')=='null' for x in s['anyOf']) else 'JsonElement'
 if '$ref' in s: return s['$ref'].split('/')[-1] if s['$ref'].split('/')[-1] in names else 'JsonElement'
 t=s.get('type'); nullable=isinstance(t,list) and 'null' in t
 if isinstance(t,list):t=next((x for x in t if x!='null'),'object')
 base={'string':'string','integer':'int','boolean':'bool','number':'double'}.get(t,'JsonElement')
 if t=='array':base=typ(s.get('items',{}))+'[]'
 return base+('?' if nullable else '')
for n in names:
 if n not in schemas:continue
 out.append('public sealed record '+n+' {')
 for k,s in schemas[n].get('properties',{}).items():
  ty=typ(s); init=' = null!;' if ty=='string' or ty.endswith('[]') or ty.startswith('Discord') else ''
  if ty=='string' and s.get('default')=='' and k not in schemas[n].get('required',[]):init=' = "";'
  if isinstance(s.get('default'), int) and not isinstance(s.get('default'),bool):init=' = '+str(s['default'])+';'
  out.append(('    [JsonRequired] ' if k in schemas[n].get('required',[]) else '    ') + f'[JsonPropertyName("{k}")] public {ty} {k[0].upper()+k[1:]} {{ get; init; }}{init}')
 out.append('}')
(root/'src/SixMd.Bot/Contracts.g.cs').write_text('\n'.join(out)+'\n')

# Reproduce the embedded validator and test policy fixture from the same snapshot.
import json
def dereference(value):
 if isinstance(value, dict):
  if '$ref' in value:return dereference(schemas[value['$ref'].split('/')[-1]])
  return {key:dereference(item) for key,item in value.items()}
 if isinstance(value, list):return [dereference(item) for item in value]
 return value
(root/'src/SixMd.Bot/config-schema.json').write_text(json.dumps(dereference(schemas['DiscordSettings']),indent=2)+'\n')
(root/'tests/SixMd.Bot.Tests/settings-defaults.json').write_text(json.dumps({key:prop.get('default',[]) for key,prop in schemas['DiscordSettings']['properties'].items()},indent=2)+'\n')
