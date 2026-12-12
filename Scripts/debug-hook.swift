#!/usr/bin/env swift
// Sends a verb to a DEBUG build's DebugHook (Sources/AgentsSessionHopper/DebugHook.swift). Release builds ignore it.
import Foundation
let verb = CommandLine.arguments.dropFirst().first ?? "frames"
DistributedNotificationCenter.default().postNotificationName(.init("com.padina.agents-session-hopper.debug"), object: verb,
                                                             userInfo: nil, deliverImmediately: true)
