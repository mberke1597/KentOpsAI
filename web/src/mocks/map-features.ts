import parks from '../data/geo/ispark-parks.json'
import stations from '../data/geo/metro-stations.json'
import junctions from '../data/geo/traffic-junctions.json'
import { buildMapFeatures } from './data'

export const mapFeatures = buildMapFeatures(parks, stations, junctions)
