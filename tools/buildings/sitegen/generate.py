"""Draw a whole site's ground (facility), its relief, or LC-39A's raised pad alone (sdxl, klein) from layout and photo guides."""
import argparse
import json
from pathlib import Path
import os
import shutil
import sys
import time


DATA = Path(os.environ.get('EARTHSTREAM_DATA') or 'D:/KSAData')


def configure(root):
    for name, folder in [('HF_HOME', 'hf'), ('TORCH_HOME', 'torch'), ('CUDA_CACHE_PATH', 'cuda'),
                         ('TMP', 'tmp'), ('TEMP', 'tmp')]:
        (root / folder).mkdir(exist_ok=True, parents=True)
        os.environ[name] = str(root / folder)
    os.environ['HF_HUB_OFFLINE'] = '1'
    os.environ['HF_HUB_DISABLE_TELEMETRY'] = '1'


def sdxl(root, guide, concrete, satellite, seed, steps, weight, style):
    import torch
    from diffusers import AutoencoderKL, ControlNetModel, StableDiffusionXLControlNetPipeline
    files = root / 'fullplate'
    kw = dict(torch_dtype=torch.float16, use_safetensors=True, local_files_only=True)
    vae = AutoencoderKL.from_pretrained(files / 'vae', **kw)
    edges = ControlNetModel.from_pretrained(files / 'edges', **kw)
    pipe = StableDiffusionXLControlNetPipeline.from_pretrained(
        files / 'base', variant='fp16', vae=vae, controlnet=edges, add_watermarker=False, **kw)
    pipe.load_ip_adapter(str(files / 'reference'), subfolder='sdxl_models',
                         weight_name='ip-adapter-plus_sdxl_vit-h.safetensors',
                         image_encoder_folder='models/image_encoder', local_files_only=True)
    pipe.set_ip_adapter_scale(style)
    pipe.vae.enable_tiling()
    pipe.enable_sequential_cpu_offload()
    # Average the style features before conditioning. No reference pixels enter the starting latent.
    with torch.inference_mode():
        def embed(image):
            return pipe.prepare_ip_adapter_image_embeds(image, None, torch.device("cuda"), 1, True)[0]
        ref = .85*embed(concrete) + .15*embed(satellite)
        return pipe(
            prompt=('True orthographic top down aerial photograph, weathered poured concrete airport apron, '
                    'empty industrial pavement filling the entire frame, pale warm gray slabs, dark expansion joints, '
                    'subtle wheel streaks, worn yellow safety stripes, faded white road markings, '
                    'scorched pavement in the centre, fine gritty mottled detail, diffuse overcast light, flat albedo'),
            negative_prompt=('oblique view, perspective, horizon, sky, models, buildings, towers, vehicles, aircraft, '
                             'rockets, water, vegetation, cast shadows, horizon, text, lettering, numbers, illustration, '
                             'drawing, wireframe, black background, border, outline, poster'),
            width=guide.width, height=guide.height, image=guide,
            controlnet_conditioning_scale=weight, control_guidance_end=.85,
            ip_adapter_image_embeds=[ref], num_inference_steps=steps, guidance_scale=5.2,
            generator=torch.Generator('cpu').manual_seed(seed)).images[0]


def surroundings(folder):
    """Is there grass, and is there gravel, on this site's map? The model draws whatever the text names."""
    import numpy as np
    from PIL import Image
    ids, inside = (np.asarray(Image.open(folder/(n+'.png'))) for n in ('classes', 'changed'))
    here = np.bincount(ids[inside > 0], minlength=256)
    return here[1] > 500, here[2] > 500


def sample(folder, site):
    """A piece of a real yard in use, where the settings name one: 256 m of the site's own photo."""
    from PIL import Image
    worn = json.loads(Path(__file__).with_name('sites').joinpath(site+'.json').read_text(encoding='utf-8')).get('worn')
    return bool(worn)


def load_klein(root):
    import torch
    from diffusers import Flux2KleinPipeline
    pipe = Flux2KleinPipeline.from_pretrained(root/'klein4b', torch_dtype=torch.bfloat16,
                                             local_files_only=True, use_safetensors=True)
    pipe.enable_sequential_cpu_offload()
    pipe.vae.enable_tiling()
    return pipe


def klein(root, guide, concrete, satellite, seed, facility=False, relief=False, grass=True, gravel=False, worn=None, pipe=None):
    import torch
    pipe = pipe or load_klein(root)
    prompt = ('Create one new photorealistic overhead pavement texture using image 1 as the exact layout plan. '
              'Interpret the dark lines as narrow weathered expansion joints with worn yellow paint alongside. '
              'Use image 2 for fine weathering, concrete colours and surface texture. Image 3 provides regional '
              'satellite colour context only. The result is a straight down, orthographic aerial view of an empty '
              'industrial launch apron. Warm light grey concrete slabs extend to all four edges. Thin black seams, '
              'restrained faded yellow safety paint, slight central exhaust staining. Flat diffuse daylight. '
              'Exclude vehicles, buildings, lettering, plants, perspective and shadows. Render a single seamless '
              'ground surface with no borders or inset images.')
    plan = guide.point(lambda value: 190 - value * .4)
    refs = [plan, concrete, satellite.resize((256,256))]
    if facility:
        prompt = ('Photorealistic vertical aerial photo of a finished, tidy, empty rocket launch complex, exactly matching '
                  'the second map. Match the first aerial photograph for scale, colour, texture and surface wear. Teal polygons '
                  'are dark still water. Green polygons are natural grass that varies in colour and in length across broad sections, as if crews worked one area and then moved to another: some sections shorter and greener, some longer, paler and drier, some recovering after being driven over, with soft transitions between them, no mowing stripes and nothing dramatic. '
                  'Light grey polygons are clean weathered flat concrete pads with thin expansion joints and slightly worn edges. '
                  'Darker grey lines are paved service roads. Keep every road, pad and edge exactly in place. Only teal areas '
                  'contain water. Empty flat foundations, overcast daylight, no buildings, structures, towers, tanks, pipes, '
                  'aircraft, vehicles, construction, rubble, ground markings, shadows or text.')
        if not grass:
            prompt = prompt.replace('Green polygons are natural grass that varies in colour and in length across broad sections, as if crews worked one area and then moved to another: some sections shorter and greener, some longer, paler and drier, some recovering after being driven over, with soft transitions between them, no mowing stripes and nothing dramatic. ', '')
            # Whatever is named gets drawn somewhere. The mapped ponds are painted afterwards.
            prompt = prompt.replace('Teal polygons are dark still water. ', '').replace('Only teal areas contain water. ', '')
            prompt = prompt.replace('a finished, tidy, empty rocket launch complex', 'a finished, tidy, empty, dry, paved rocket launch complex')
            import numpy as np
            from PIL import Image
            plan = np.array(guide)
            teal = (plan == (49, 89, 99)).all(axis=-1)
            plan[teal] = (196, 172, 124) if gravel else (200, 198, 188)
            guide = Image.fromarray(plan)
        if gravel:
            prompt += ' Tan polygons are level, dry, compacted sandy gravel, tan all over.'
        refs = [satellite, guide]
        if worn:
            prompt = ('Photorealistic vertical aerial photo of an industrial rocket launch yard by the sea, empty of equipment, exactly matching '
                      'the second map and the first aerial photograph. Light grey areas of the map are grey concrete, worn and patched slab by slab '
                      'in slightly different greys, with thin joints, faint oil stains and a little sand blown over it. Tan areas are pale packed sand '
                      'and shell, uneven, with soft damp brown patches as in the first photograph and a few faint tyre marks. Light tan bands are sandy '
                      'haul roads with two wheel ways. There are no paved roads and no darker grey bands: where vehicles cross the concrete they leave only '
                      'a very faint, soft haze of pale sandy dust along their paths, no rubber and no dark or black marks at all, fading out before they reach a pad. Keep every surface, road, patch and edge exactly in place; '
                      'faint tyre marks only on the sandy tracks. Two clean round concrete launch pads with thin joints. Overcast daylight, no buildings, '
                      'structures, towers, tanks, pipes, vehicles, shadows, plants or text.')
    if relief:
        prompt = ('Produce one monochrome grayscale PBR micro displacement map of the entire ground in image 1. '
                  'Image 2 supplies exact boundaries. Match the plan exactly. Flat middle gray concrete with '
                  'thin dark joints. Small pebbly gray noise for gravel. Rough fine '
                  'speckled grey grass, uniform mid grey water. Only small variations around neutral grey. '
                  'Orthographic ground surface texture, no buildings, shadows, lighting, text or borders.')
    return pipe(prompt=prompt, image=refs,
                width=guide.width, height=guide.height, guidance_scale=1.0, num_inference_steps=4,
                generator=torch.Generator('cpu').manual_seed(seed)).images[0]


def blur(a, sigma):
    """Gaussian blur of an (h, w, c) array on the GPU's own library, so the model's environment needs no scipy."""
    import numpy as np
    import torch
    k = int(sigma*3)
    x = torch.arange(-k, k+1, dtype=torch.float32)
    g = torch.exp(-x*x/(2*sigma*sigma))
    g /= g.sum()
    t = torch.from_numpy(np.ascontiguousarray(a)).permute(2, 0, 1)[:, None]
    t = torch.nn.functional.pad(t, (k, k, k, k), mode='reflect')
    t = torch.nn.functional.conv2d(t, g.view(1, 1, 1, -1))
    t = torch.nn.functional.conv2d(t, g.view(1, 1, -1, 1))
    return t[:, 0].permute(1, 2, 0).numpy()


def ramp(n, low, high, overlap):
    """Weight along one tile edge: 1 in the middle, a smoothstep over the overlap towards a neighbour."""
    import numpy as np
    w = np.ones(n, np.float32)
    r = (np.arange(overlap, dtype=np.float32)+.5)/overlap
    r = r*r*(3-2*r)
    if low:
        w[:overlap] = r
    if high:
        w[-overlap:] = r[::-1]
    return w


def tiles(size, count, overlap=160):
    """(metres per tile, [west edges in metres]) for count x count tiles that overlap by about `overlap` metres."""
    side = -(-(size+(count-1)*overlap)//count/8)*8       # a multiple of 8 m: 16 px at two a metre
    side = int(min(side, size))
    return side, [round(i*(size-side)/(count-1)) for i in range(count)]


def tiled(root, folder, guide, photo, seed, count, one_metre, cover, draw, scale=2, reuse=False):
    """The same drawing as one call of `draw(guide, photo)` makes at a metre a pixel, made in count x count overlapping
    pieces at `scale` pixels a metre and feathered together. Each piece is brought to the one-metre drawing's broad tone."""
    import numpy as np
    from PIL import Image
    size = guide.width
    side, at = tiles(size, count)
    pixels = side*scale
    out = folder/f'tiles-{seed}'
    out.mkdir(exist_ok=True)
    reference = np.asarray(one_metre.resize((size*scale,)*2, Image.Resampling.LANCZOS), np.float32)
    total, weight = np.zeros((size*scale, size*scale, 3), np.float32), np.zeros((size*scale, size*scale, 1), np.float32)
    lap = (side-(at[1]-at[0]))*scale if count > 1 else 1
    start = time.monotonic()
    for j, y in enumerate(at):
        for i, x in enumerate(at):
            box = (x, y, x+side, y+side)
            k = photo.width/size
            file = out/f'tile-{j}{i}.png'
            tile = Image.open(file).convert('RGB') if reuse and file.exists() else draw(guide.crop(box).resize((pixels,)*2, Image.Resampling.NEAREST),
                        photo.crop(tuple(round(v*k) for v in box)).resize((pixels,)*2, Image.Resampling.LANCZOS))
            if tile.size != (pixels, pixels):
                raise ValueError(f'Unexpected tile size {tile.size}')
            tile.save(file)       # kept to look at
            print('tile', j, i, round(time.monotonic()-start), 'seconds', flush=True)
            a = np.asarray(tile, np.float32)
            Y, X = y*scale, x*scale
            ref = reference[Y:Y+pixels, X:X+pixels]
            # Only the broad tone comes from the one-metre drawing (a blur of 20 m).
            a = a+blur(ref, 10*scale)-blur(a, 10*scale)
            w = (ramp(pixels, i > 0, i < count-1, lap)[None, :]*ramp(pixels, j > 0, j < count-1, lap)[:, None])[..., None]+1e-4
            total[Y:Y+pixels, X:X+pixels] += a*w
            weight[Y:Y+pixels, X:X+pixels] += w
    made = np.clip(total/weight, 0, 255)
    if cover is not None:
        # The model invents things outside the fence, which the game never shows: keep the one-metre drawing out there.
        from PIL import ImageFilter
        near = cover.filter(ImageFilter.MaxFilter(21)).resize((size*scale,)*2, Image.Resampling.BILINEAR)
        near = np.asarray(near.filter(ImageFilter.GaussianBlur(8*scale)), np.float32)[..., None]/255
        made = made*near+reference*(1-near)
    return Image.fromarray(np.rint(made).astype(np.uint8))


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('model', choices=['sdxl', 'klein', 'facility', 'relief'])
    p.add_argument('site')
    p.add_argument('--root', type=Path, default=DATA, help='data root: guides and results under sitegen/<site>')
    p.add_argument('--models', type=Path, default=DATA/'sitegen', help='where fetch_models.py put the models')
    p.add_argument('--seed', type=int)
    p.add_argument('--tiles', type=int, default=0, metavar='N', help='facility and relief only: draw in N x N overlapping tiles at 2 px/m (2048 px) instead of 1 px/m; N=3 takes about 4 minutes')
    p.add_argument('--reuse', action='store_true', help='with --tiles: take tiles already in tiles-<seed> instead of drawing them again')
    p.add_argument('--steps', type=int, default=28)
    p.add_argument('--control', type=float, default=.78)
    p.add_argument('--style', type=float, default=.60)
    args = p.parse_args()
    root = args.models.resolve()
    configure(root)
    folder = args.root/'sitegen'/args.site
    if args.seed is None:
        args.seed = json.loads(Path(__file__).with_name('sites').joinpath(args.site+'.json').read_text(encoding='utf-8'))['seed']
    if args.model != 'sdxl':
        sys.path.insert(0, str(root/'klein-lib'))
    import torch
    from PIL import Image
    import numpy as np
    relief = args.model == 'relief'
    facility = args.model == 'facility' or relief
    names = ('facility-plan', 'facility-photo') if facility else ('layout', 'apron', 'satellite')
    if relief:
        names = ('facility-plan', f'facility-{args.seed}')
    inputs = [Image.open(folder/(x+'.png')).convert('RGB') for x in names]
    if facility:
        inputs.insert(1, None)  # No separate concrete sample for the facility.
    if relief and inputs[2].size != inputs[0].size:
        inputs[2] = inputs[2].resize(inputs[0].size, Image.Resampling.BOX)    # a tiled drawing, down to the plan's pitch
    if args.tiles and not facility:
        raise SystemExit('--tiles is for the facility and relief models')
    print(torch.cuda.get_device_name(), args.model, flush=True)
    start = time.monotonic()
    if args.model == 'sdxl':
        im = sdxl(root, *inputs, args.seed, args.steps, args.control, args.style)
    else:
        flags = (surroundings(folder) if facility else ())
        used = sample(folder, args.site) if facility and not relief else None
        if args.tiles:
            guide, _, photo = inputs
            if relief:
                # The tiles need the new drawing at 2 px/m as the second map.
                photo = Image.open(folder/f'facility-{args.seed}.png').convert('RGB')
                if photo.width == guide.width:
                    raise SystemExit(f'facility-{args.seed}.png is at 1 px/m: run the facility model with --tiles first')
            pipe = load_klein(root)
            kept = folder/f'{args.model}-{args.seed}-1m.png'
            if not kept.exists():
                current = folder/f'{args.model}-{args.seed}.png'
                if not current.exists() or Image.open(current).width != guide.width:
                    raise SystemExit(f'{kept.name} is missing: run the {args.model} model without --tiles first (the tiles take its broad tone)')
                shutil.copyfile(current, kept)
            one = Image.open(kept).convert('RGB')
            cover = Image.open(folder/'coverage.png').convert('L').point(lambda v: 255 if v else 0) if (folder/'coverage.png').exists() else None
            im = tiled(root, folder, guide, photo, args.seed, args.tiles, one, cover,
                       lambda g, ph: klein(root, g, None, ph, args.seed, facility, relief, *flags, used, pipe=pipe), reuse=args.reuse)
            inputs[0] = im       # for the size check below
        else:
            im = klein(root, *inputs, args.seed, facility, relief, *flags, used)
    if im.size != inputs[0].size or np.asarray(im).std() < 3:
        raise ValueError(f'Unexpected model output {im.size}')
    if not facility:
        # Match the baked atlas rectangle. Keep the UV bounds independent of the model's stride.
        x, y = im.width/2, im.height/2
        box = (x-71.5*6.75, y-88*6.75, x+71.5*6.75, y+88*6.75)
        im = im.resize((1024,1168), Image.Resampling.LANCZOS, box=box)
    out = folder/f'{args.model}-{args.seed}.png'
    im.save(out)
    print(out, round(time.monotonic()-start,1), 'seconds', round(torch.cuda.max_memory_allocated()/2**30,2),'GiB')


if __name__ == '__main__':
    main()
