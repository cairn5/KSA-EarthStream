"""Spherical web-mercator (EPSG:3857) XYZ tile maths, the scheme Leaflet requests."""

import math

import numpy as np

EARTH_A = 6378137.0                 # EPSG:3857 sphere radius
ORIGIN = math.pi * EARTH_A          # half the world width in metres
TILE = 256


def tile_bounds(z, x, y):
    """(minx, miny, maxx, maxy) in EPSG:3857 metres of tile z/x/y (y grows southwards)."""
    size = 2 * ORIGIN / (1 << z)
    minx = -ORIGIN + x * size
    maxy = ORIGIN - y * size
    return (minx, maxy - size, minx + size, maxy)


def lonlat_to_merc(lon, lat):
    lat = np.clip(lat, -85.05112878, 85.05112878)
    mx = np.radians(lon) * EARTH_A
    my = EARTH_A * np.log(np.tan(np.pi / 4 + np.radians(lat) / 2))
    return mx, my


def merc_to_lonlat(mx, my):
    lon = np.degrees(np.asarray(mx) / EARTH_A)
    lat = np.degrees(np.arctan(np.sinh(np.asarray(my) / EARTH_A)))
    return lon, lat


def world_pixel(lon, lat, z):
    """Global pixel coordinates at zoom z (origin top-left), used to stitch previews."""
    mx, my = lonlat_to_merc(lon, lat)
    scale = TILE * (1 << z) / (2 * ORIGIN)
    return (mx + ORIGIN) * scale, (ORIGIN - my) * scale


def ground_res(z, lat):
    """Metres on the ground per tile pixel at zoom z and latitude lat."""
    return 2 * ORIGIN / (TILE * (1 << z)) * math.cos(math.radians(lat))


def pixel_lonlat_grid(bounds, width, height):
    """lon, lat arrays (height x width) of pixel centres within mercator bounds."""
    minx, miny, maxx, maxy = bounds
    xs = minx + (np.arange(width) + 0.5) * (maxx - minx) / width
    ys = maxy - (np.arange(height) + 0.5) * (maxy - miny) / height
    mx, my = np.meshgrid(xs, ys)
    return merc_to_lonlat(mx, my)


def bounds_to_lonlat(bounds):
    """(west, south, east, north) degrees of mercator bounds."""
    lon0, lat0 = merc_to_lonlat(bounds[0], bounds[1])
    lon1, lat1 = merc_to_lonlat(bounds[2], bounds[3])
    return float(lon0), float(lat0), float(lon1), float(lat1)
