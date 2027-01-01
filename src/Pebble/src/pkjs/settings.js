// The settings page's values. Clay saves them in localStorage under CLAY_KEY, by message key name.

var models = require('./models');
var nocturne = require('./nocturne');

var CLAY_KEY = 'clay-settings';

var SettingKey = Object.freeze({
  ServerUrl: 'ServerUrl',
  Units: 'Units',
  SignOut: 'SignOut',
  SendHealth: 'SendHealth',
  ShowAlerts: 'ShowAlerts',
  ShareValues: 'ShareValues'
});

// The settings page's items that hold no setting.
var ItemId = Object.freeze({
  SignInButton: 'SignInButton',
  SignInStatus: 'SignInStatus'
});

var UnitsSetting = Object.freeze({
  Server: 'Server',
  MgDl: models.GlucoseUnit.MgDl,
  Mmol: models.GlucoseUnit.Mmol
});

function read(store) {
  var values = store.get(CLAY_KEY) || {};
  return {
    serverUrl: values[SettingKey.ServerUrl] || '',
    units: values[SettingKey.Units] || UnitsSetting.Server,
    signOut: values[SettingKey.SignOut] === true,
    shareValues: values[SettingKey.ShareValues] === true
  };
}

// Which setting turns on which nocturne.js `Feature`.
var FEATURE_SETTINGS = Object.freeze({
  SendHealth: nocturne.Feature.Health,
  ShowAlerts: nocturne.Feature.Alerts
});

// The features that the person turned on.
function features(store) {
  var values = store.get(CLAY_KEY) || {};
  return Object.keys(FEATURE_SETTINGS)
    .filter(function (key) { return values[key] === true; })
    .map(function (key) { return FEATURE_SETTINGS[key]; });
}

// Sign-out is an action, not a state: clear it once it is done.
function clearSignOut(store) {
  var values = store.get(CLAY_KEY) || {};
  values[SettingKey.SignOut] = false;
  store.set(CLAY_KEY, values);
}

// What the person agreed to for one server. Another one needs a new yes, also in the open settings page,
// whose Save writes the toggles as they stand there.
var CONSENTS = Object.freeze([SettingKey.SendHealth, SettingKey.ShareValues]);

function withdrawConsent(store) {
  var values = store.get(CLAY_KEY) || {};
  CONSENTS.forEach(function (key) { values[key] = false; });
  store.set(CLAY_KEY, values);
}

function saveServerUrl(store, serverUrl) {
  var values = store.get(CLAY_KEY) || {};
  values[SettingKey.ServerUrl] = serverUrl;
  store.set(CLAY_KEY, values);
}

module.exports = {
  SettingKey: SettingKey,
  ItemId: ItemId,
  UnitsSetting: UnitsSetting,
  FEATURE_SETTINGS: FEATURE_SETTINGS,
  CONSENTS: CONSENTS,
  read: read,
  features: features,
  saveServerUrl: saveServerUrl,
  clearSignOut: clearSignOut,
  withdrawConsent: withdrawConsent
};
