// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

namespace Silverback.Messaging.Validation;

internal static class MessageValidator
{
    private static readonly ConcurrentDictionary<Type, List<PropertyInfo>> NestedObjectPropertiesCache = new();

    public static bool IsValid(
        object message,
        MessageValidationMode validationMode,
        [NotNullWhen(false)] out string? validationErrors)
    {
        bool validMessage = TryValidateObject(message, new VisitedReferences(), out IReadOnlyList<ValidationResult> results);

        if (validMessage)
        {
            validationErrors = null;
            return true;
        }

        validationErrors = string.Join(
            "",
            results.Select(validationResult => $"{Environment.NewLine}- {validationResult.ErrorMessage}"));

        if (validationMode == MessageValidationMode.ThrowException)
            throw new MessageValidationException($"The message is not valid: {validationErrors}");

        return false;
    }

    private static bool TryValidateObject(
        object obj,
        VisitedReferences visitedReferences,
        out IReadOnlyList<ValidationResult> validationResults)
    {
        ValidationContext validationContext = new(obj);

        List<ValidationResult> results = [];
        validationResults = results;
        bool result = Validator.TryValidateObject(obj, validationContext, results, true);

        visitedReferences.ValidatedObjects.Add(obj);
        bool nestedObjectsResult = ValidateNestedObjects(obj, results, visitedReferences);

        return result && nestedObjectsResult;
    }

    private static bool ValidateNestedObjects(object obj, List<ValidationResult> results, VisitedReferences visitedReferences)
    {
        bool result = true;

        foreach (PropertyInfo property in GetNestedObjectProperties(obj))
        {
            object? value = property.GetValue(obj);

            if (value == null)
                continue;

            if (value is IEnumerable<object> valueEnumerable)
            {
                if (visitedReferences.EnumeratedCollections.Add(valueEnumerable))
                    result &= ValidateNestedEnumerable(valueEnumerable, results, visitedReferences);
            }
            else
            {
                result &= ValidateNestedObject(value, results, visitedReferences);
            }
        }

        return result;
    }

    private static bool ValidateNestedEnumerable(
        IEnumerable<object> enumerable,
        List<ValidationResult> results,
        VisitedReferences visitedReferences)
    {
        bool result = true;

        foreach (object? valueItem in enumerable)
        {
            if (valueItem == null)
                continue;

            bool nextResult = ValidateNestedObject(valueItem, results, visitedReferences);
            if (result)
                result = nextResult;
        }

        return result;
    }

    private static bool ValidateNestedObject(object obj, List<ValidationResult> results, VisitedReferences visitedReferences)
    {
        if (visitedReferences.ValidatedObjects.Contains(obj) ||
            TryValidateObject(obj, visitedReferences, out IReadOnlyList<ValidationResult> nestedResults))
        {
            return true;
        }

        results.AddRange(nestedResults);
        return false;
    }

    private static List<PropertyInfo> GetNestedObjectProperties(object obj)
    {
        Type type = obj.GetType();

        return NestedObjectPropertiesCache.GetOrAdd(
            type,
            static addedType => GetNestedObjectProperties(addedType));
    }

    private static List<PropertyInfo> GetNestedObjectProperties(Type type)
    {
        // The arrays that aren't enumerated as IEnumerable<object> (value type or multidimensional arrays) are skipped like the primitives:
        // their properties would otherwise be validated, and SyncRoot returns the array itself, causing an infinite recursion
        if (type.IsPrimitive || type.IsArray && (type.GetElementType()!.IsValueType || type.GetArrayRank() > 1))
            return [];

        return
        [
            .. type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(propertyInfo => propertyInfo.CanRead && propertyInfo.GetIndexParameters().Length == 0)
                .Where(propertyInfo => NestedTypeMustBeValidated(propertyInfo.PropertyType))
        ];
    }

    private static bool NestedTypeMustBeValidated(Type type)
    {
        if (type == typeof(string) || type.IsValueType || type == typeof(Type))
            return false;

        if (type.IsArray && type.HasElementType)
        {
            Type elementType = type.GetElementType()!;
            return NestedTypeMustBeValidated(elementType);
        }

        return true;
    }

    // Each object is validated and each collection enumerated once, even when referenced multiple times: a reference back to an object
    // being validated (a cycle in the object graph) would otherwise recurse forever, and a shared object or collection would be visited
    // once per reference
    private sealed class VisitedReferences
    {
        public HashSet<object> ValidatedObjects { get; } = new(ReferenceEqualityComparer.Instance);

        public HashSet<object> EnumeratedCollections { get; } = new(ReferenceEqualityComparer.Instance);
    }
}
