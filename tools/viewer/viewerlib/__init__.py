"""EarthStream data viewer: shared code for serve.py and render_previews.py.

Everything here is read-only with respect to the data: it reads raw rasters and baked
pyramids under the data root and only ever writes into its own tile cache.
"""
