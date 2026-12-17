"""Draw a whole site's ground (facility), its relief, or LC-39A's raised pad alone (sdxl, klein) from layout and photo guides."""
import argparse
import json
from pathlib import Path
import os
import sys
import time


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


def klein(root, guide, concrete, satellite, seed, facility=False, relief=False, grass=True, gravel=False, worn=None):
    import torch
    from diffusers import Flux2KleinPipeline
    pipe = Flux2KleinPipeline.from_pretrained(root/'klein4b', torch_dtype=torch.bfloat16,
                                             local_files_only=True, use_safetensors=True)
    pipe.enable_sequential_cpu_offload()
    pipe.vae.enable_tiling()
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
                  'are dark still water. Green polygons are evenly mown grass with faint mowing lines and soft natural variation. '
                  'Light grey polygons are clean weathered flat concrete pads with thin expansion joints and slightly worn edges. '
                  'Darker grey lines are paved service roads. Keep every road, pad and edge exactly in place. Only teal areas '
                  'contain water. Empty flat foundations, overcast daylight, no buildings, structures, towers, tanks, pipes, '
                  'aircraft, vehicles, construction, rubble, ground markings, shadows or text.')
        if not grass:
            prompt = prompt.replace('Green polygons are evenly mown grass with faint mowing lines and soft natural variation. ', '')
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
                      'haul roads with two wheel ways. Darker grey bands are worn concrete roads. Keep every surface, road, patch and edge exactly in place; '
                      'tyre marks only along the roads. Two clean round concrete launch pads with thin joints. Overcast daylight, no buildings, '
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


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('model', choices=['sdxl', 'klein', 'facility', 'relief'])
    p.add_argument('site')
    p.add_argument('--root', type=Path, default=Path('D:/KSAData'), help='data root: guides and results under sitegen/<site>')
    p.add_argument('--models', type=Path, default=Path('D:/KSAData/sitegen'), help='where fetch_models.py put the models')
    p.add_argument('--seed', type=int)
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
    print(torch.cuda.get_device_name(), args.model, flush=True)
    start = time.monotonic()
    if args.model == 'sdxl':
        im = sdxl(root, *inputs, args.seed, args.steps, args.control, args.style)
    else:
        im = klein(root, *inputs, args.seed, facility, relief, *(surroundings(folder) if facility else ()), sample(folder, args.site) if facility and not relief else None)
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
