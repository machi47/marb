#!/usr/bin/env python3
"""Synthetic FFmpeg CLI qualification; NOT a .NET module/worker test or hardware claim."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time


def sha(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def run(args, cwd, *, check=True, stdout=None):
    return subprocess.run(args, cwd=cwd, check=check, stdout=stdout or subprocess.PIPE,
                          stderr=subprocess.PIPE, timeout=45)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--ffmpeg', default=shutil.which('ffmpeg'))
    parser.add_argument('--ffprobe', default=shutil.which('ffprobe'))
    parser.add_argument('--json', type=Path)
    args = parser.parse_args()
    if not args.ffmpeg or not args.ffprobe:
        parser.error('FFmpeg and FFprobe required')
    ff, fp = str(Path(args.ffmpeg).resolve()), str(Path(args.ffprobe).resolve())
    base = [ff, '-nostdin', '-v', 'error', '-xerror', '-max_alloc', '134217728', '-filter_threads', '2']
    report = {'scope': 'CLI synthetic fixture qualification only', 'tools': {}, 'cases': []}
    with tempfile.TemporaryDirectory(prefix='marb-compression-') as tmp:
        w = Path(tmp)
        for name, path in [('ffmpeg', ff), ('ffprobe', fp)]:
            report['tools'][name] = {'version': run([path, '-version'], w).stdout.decode().splitlines()[0],
                                     'sha256': sha(Path(path))}

        def probe(path):
            return json.loads(run([fp, '-v', 'error', '-max_alloc', '134217728', '-protocol_whitelist', 'file,pipe',
                                   '-f', 'mov', '-show_streams', '-show_format', '-show_chapters', '-of', 'json', str(path)], w).stdout)

        def frames(path):
            result = json.loads(run([fp, '-v', 'error', '-max_alloc', '134217728', '-protocol_whitelist', 'file,pipe',
                                     '-f', 'mov', '-threads', '2', '-select_streams', 'v:0', '-show_frames', '-show_entries',
                                     'frame=best_effort_timestamp_time', '-of', 'json', str(path)], w).stdout)
            return [float(x['best_effort_timestamp_time']) for x in result['frames']]

        def packets(path, index):
            result = json.loads(run([fp, '-v', 'error', '-max_alloc', '134217728', '-protocol_whitelist', 'file,pipe',
                                     '-f', 'mov', '-select_streams', str(index), '-show_packets', '-show_data_hash', 'sha256',
                                     '-show_entries', 'packet=pts_time,dts_time,duration_time,data_hash,side_data_list',
                                     '-of', 'json', str(path)], w).stdout)
            return result['packets']

        def measured(command, output):
            # Linux GNU time is optional; do not invent memory data elsewhere.
            tm = w / 'time.txt'
            tm.unlink(missing_ok=True)
            timer = '/usr/bin/time' if os.name == 'posix' and Path('/usr/bin/time').is_file() else None
            start = time.perf_counter()
            with output.open('wb') as out:
                run(([timer, '-f', '%M', '-o', str(tm)] if timer else []) + command, w, stdout=out)
            peak = int(tm.read_text().strip()) if tm.exists() else None
            return {'wall_seconds': round(time.perf_counter() - start, 4), 'peak_rss_kib': peak}

        def make_video(path, *, vfr=False, audio=False, subtitle=False, odd=False, hdr=False):
            size = '321x241' if odd else '320x240'
            lavfi = ('testsrc' if odd else 'testsrc2') + f'=size={size}:rate=30:duration=3'
            command = base + ['-f', 'lavfi', '-i', lavfi]
            if audio:
                command += ['-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000:duration=3']
            if subtitle:
                (w / 'sub.srt').write_text('1\n00:00:00,100 --> 00:00:01,000\nSynthetic subtitle\n')
                command += ['-f', 'srt', '-i', 'sub.srt']
            if vfr:
                command += ['-vf', 'select=not(eq(mod(n\\,5)\\,1))', '-fps_mode', 'vfr']
            command += ['-c:v', 'mpeg4' if odd else 'libx264', '-threads', '2', '-pix_fmt', 'yuv420p10le' if hdr else 'yuv420p', '-bf', '0']
            command += ['-q:v', '2'] if odd else ['-crf', '12']
            if audio:
                command += ['-c:a', 'aac']
            if subtitle:
                command += ['-c:s', 'mov_text']
            command += ['-color_range', 'tv', '-colorspace', 'bt2020nc' if hdr else 'bt709',
                        '-color_trc', 'smpte2084' if hdr else 'bt709', '-color_primaries', 'bt2020' if hdr else 'bt709',
                        '-metadata', 'title=Marb synthetic', '-metadata', 'creation_time=2020-01-01T00:00:00Z', str(path)]
            run(command, w)

        colors = [('color_range', '-color_range'), ('color_space', '-colorspace'), ('color_transfer', '-color_trc'),
                  ('color_primaries', '-color_primaries'), ('chroma_location', '-chroma_sample_location')]
        structural = {'major_brand', 'minor_version', 'compatible_brands', 'encoder', 'vendor_id'}
        norm = lambda v: '' if v in (None, '', 'unknown', 'unspecified') else v

        def matching_tags(a, b):
            return all(b.get('tags', {}).get(k) == v for k, v in a.get('tags', {}).items() if k not in structural)

        def video_case(name, *, dimensions=None, seekable=False, **kw):
            src, dst = w / (name + '.mp4'), w / (name + '-out.mp4')
            make_video(src, **kw)
            old = probe(src)
            v = next(s for s in old['streams'] if s['codec_type'] == 'video')
            if kw.get('hdr'):
                assert v['pix_fmt'] != 'yuv420p' or v.get('color_transfer') == 'smpte2084'
                report['cases'].append({'name': name, 'status': 'rejected_by_profile_predicate', 'input_bytes': src.stat().st_size,
                                        'pix_fmt': v['pix_fmt'], 'color_transfer': v.get('color_transfer')})
                return
            if kw.get('odd') and dimensions is None:
                assert v['width'] % 2 or v['height'] % 2
                report['cases'].append({'name': name, 'status': 'rejected_by_profile_predicate',
                                        'width': v['width'], 'height': v['height'], 'input_bytes': src.stat().st_size})
                return
            command = base + ['-protocol_whitelist', 'file,pipe', '-f', 'mov', '-threads', '2', '-noautorotate', '-err_detect', 'explode',
                              '-i', str(src), '-map', '0', '-map_metadata', '0', '-map_chapters', '0', '-c', 'copy',
                              '-c:v', 'libx264', '-threads', '2', '-preset', 'medium', '-pix_fmt', 'yuv420p', '-crf', '23']
            if dimensions:
                command += ['-vf', f'scale={dimensions[0]}:{dimensions[1]}:flags=lanczos,setsar=1']
            command += ['-bf', '0', '-fps_mode', 'passthrough', '-enc_time_base', 'demux']
            for key, flag in colors:
                if norm(v.get(key)):
                    command += [flag, v[key]]
            if seekable:
                command += ['-movflags', '+faststart+use_metadata_tags', '-f', 'mp4', '-n', str(dst)]
                prlimit = shutil.which('prlimit')
                if not prlimit:
                    report['cases'].append({'name': name, 'status': 'hard_file_cap_unavailable'})
                    return
                resource = measured([prlimit, '--fsize=1048576:1048576', '--'] + command, w / (name + '-stdout.txt'))
                assert dst.stat().st_size <= 1048576
            else:
                command += ['-movflags', '+frag_keyframe+delay_moov+default_base_moof+use_metadata_tags', '-f', 'mp4', 'pipe:1']
                resource = measured(command, dst)
            new = probe(dst)
            a, b = frames(src), frames(dst)
            max_pts = max((abs(x-y) for x,y in zip(a,b)), default=0)
            matching = len(a) == len(b) and max_pts <= .002
            metadata = matching_tags(old['format'], new['format']) and len(old['streams']) == len(new['streams'])
            packet_match = True
            duration_match = True
            color_match = True
            stream_checks = True
            for s, t in zip(old['streams'], new['streams']):
                metadata &= matching_tags(s,t) and s.get('disposition') == t.get('disposition')
                stream_checks &= s['codec_type'] == t['codec_type']
                duration_match &= all(k in s and k in t and abs(float(s[k])-float(t[k])) <= .002 for k in ('start_time','duration'))
                if s['codec_type'] == 'video':
                    color_match &= all(norm(s.get(k)) == norm(t.get(k)) for k,_ in colors)
                    stream_checks &= t['codec_name'] == 'h264' and t['pix_fmt'] == 'yuv420p' and (t['width'],t['height']) == (dimensions or (s['width'],s['height']))
                else:
                    packet_match &= packets(src, s['index']) == packets(dst, t['index'])
                    stream_checks &= s['codec_name'] == t['codec_name'] and s.get('sample_rate') == t.get('sample_rate') and s.get('channels') == t.get('channels')
            run(base + ['-protocol_whitelist','file,pipe','-f','mov','-threads','2','-err_detect','explode','-i',str(dst),'-map','0:v:0','-map','0:a?','-f','null','pipe:1'],w)
            passed = matching and metadata and packet_match and duration_match and color_match and stream_checks
            entry = {'name': name, 'status': 'profile_checks_passed' if passed else 'rejected_by_profile_checks',
                     'input_bytes': src.stat().st_size, 'output_bytes': dst.stat().st_size,
                     'frames_in': len(a), 'frames_out': len(b), 'max_pts_delta_seconds': round(max_pts,6),
                     'metadata_match': bool(metadata), 'copied_packets_match': bool(packet_match),
                     'stream_duration_match': bool(duration_match), 'color_match': bool(color_match),
                     'stream_checks': bool(stream_checks), 'decode_ok': True, **resource}
            if passed and not dimensions:
                result = run([ff,'-nostdin','-v','error','-i',str(src),'-i',str(dst),'-filter_complex_threads','1',
                              '-lavfi','[0:v][1:v]ssim=stats_file=-','-f','null','-'],w).stdout.decode()
                vals = [float(v) for v in re.findall(r'All:([0-9.]+)',result)]
                if vals:
                    entry['ssim_mean'] = round(sum(vals)/len(vals),6)
            report['cases'].append(entry)
            if seekable or not (kw.get('audio') or kw.get('subtitle') or kw.get('odd')):
                assert passed, entry

        width,height=127,95
        raw=bytes(c for y in range(height) for x in range(width) for c in (x%256,y%256,(x+y)%256))
        ppm,png=w/'odd.ppm',w/'odd.png'
        ppm.write_bytes(f'P6\n{width} {height}\n255\n'.encode()+raw)
        metrics=measured([ff,'-nostdin','-v','error','-xerror','-max_alloc','134217728','-protocol_whitelist','file,pipe','-f','ppm_pipe','-threads','2', '-i',str(ppm),'-frames:v','1','-threads','2','-c:v','png','-pix_fmt','rgb24','-compression_level','9','-pred','mixed','-f','image2pipe','pipe:1'],png)
        decoded=run([ff,'-nostdin','-v','error','-xerror','-max_alloc','134217728','-protocol_whitelist','file,pipe','-f','png_pipe','-threads','2','-err_detect','explode','-i',str(png),'-frames:v','1','-threads','1','-pix_fmt','rgb24','-f','rawvideo','pipe:1'],w).stdout
        assert decoded==raw
        report['cases'].append({'name':'odd_ppm_pixel_lossless','status':'profile_checks_passed','input_bytes':ppm.stat().st_size,'output_bytes':png.stat().st_size,'pixel_sha256':hashlib.sha256(raw).hexdigest(),'exact_pixels':True,**metrics})
        video_case('cfr_video')
        video_case('vfr_video',vfr=True)
        video_case('aac_copy',audio=True)
        video_case('subtitle_copy',subtitle=True)
        video_case('aac_seekable_copy',audio=True,seekable=True)
        video_case('subtitle_seekable_copy',subtitle=True,seekable=True)
        if shutil.which('prlimit'):
            capped=w/'capped.mp4'
            bad=run([shutil.which('prlimit'),'--fsize=1024:1024','--']+base+['-f','lavfi','-i','testsrc2=size=320x240:rate=30:duration=3','-c:v','libx264','-threads','2','-f','mp4',str(capped)],w,check=False)
            assert bad.returncode!=0 and capped.stat().st_size<=1024
            report['cases'].append({'name':'hard_file_limit','status':'limit_enforced','partial_bytes':capped.stat().st_size,'exit_code':bad.returncode})
            capped.unlink()
        video_case('odd_video',odd=True)
        video_case('odd_video_downscale',odd=True,dimensions=(320,240))
        video_case('hdr_video',hdr=True)
        damaged=w/'damaged.mp4'
        damaged.write_bytes(b'\x00\x00\x00\x18ftypisom'+b'\x00'*12)
        bad=run([fp,'-v','error','-protocol_whitelist','file,pipe','-f','mov','-show_streams','-of','json',str(damaged)],w,check=False)
        assert bad.returncode!=0
        report['cases'].append({'name':'corrupted_mp4','status':'probe_rejected','input_bytes':damaged.stat().st_size})
        enc=run([ff,'-hide_banner','-encoders'],w).stdout.decode()
        for codec,backend in [('libx264','software'),('h264_nvenc','nvidia'),('h264_qsv','intel'),('h264_amf','amd'),('h264_vaapi','vaapi')]:
            listed=bool(re.search(r'(?m)^\s*V\S{5}\s+'+re.escape(codec)+r'\s',enc))
            if not listed or codec=='h264_vaapi':
                report['cases'].append({'name':codec,'status':'not_configured','listed':listed,'backend':backend})
                continue
            smoke=base+['-f','lavfi','-i','color=c=black:s=128x128:r=24','-frames:v','4','-c:v',codec,'-threads','2']
            if codec=='libx264': smoke+=['-preset','medium']
            smoke+=['-pix_fmt','nv12' if codec=='h264_qsv' else 'yuv420p','-b:v','512k','-f','h264','pipe:1']
            tested=run(smoke,w,check=False)
            report['cases'].append({'name':codec,'status':'smoke_passed' if tested.returncode==0 and tested.stdout else 'smoke_failed','listed':listed,'backend':backend,'output_bytes':len(tested.stdout)})
            if backend=='software': assert tested.returncode==0 and tested.stdout
    output=json.dumps(report,indent=2,sort_keys=True)+'\n'
    if args.json: args.json.write_text(output)
    print(output,end='')


if __name__=='__main__':
    main()
